"""T06 Validation & ReleaseGate + T07 CPU latency & parity checks + artifact deployment to Unity StreamingAssets.

Run directly:
    python -m training.release_gate
"""
from __future__ import annotations

import json
import os
import shutil
import time
from typing import Dict, List

import numpy as np
import onnxruntime as ort

from .calibrate_m02 import calibrate_m02_tables
from .sota_tabular import configure_cpu_torch
from .train_m01_pace import train_and_export_m01_ensemble
from .train_tactical_response import train_and_export_tactical_response


def benchmark_ensemble_onnx_latency_ms(onnx_paths: List[str], input_dim: int, runs: int = 200) -> Dict[str, float]:
    """Benchmarks full end-to-end CPU latency across all ensemble member ONNX sessions.

    Uses single-threaded sequential SessionOptions (best practice for tiny batch=1 real-time inference:
    eliminates OpenMP thread-pool wake jitter on Windows CPU).
    """
    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    so.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    sessions = [ort.InferenceSession(p, sess_options=so, providers=["CPUExecutionProvider"]) for p in onnx_paths]
    in_names = [s.get_inputs()[0].name for s in sessions]
    x = np.zeros((1, input_dim), dtype=np.float32)
    for _ in range(30):
        for s, name in zip(sessions, in_names):
            s.run(None, {name: x})
    times = []
    for _ in range(runs):
        t0 = time.perf_counter()
        for s, name in zip(sessions, in_names):
            s.run(None, {name: x})
        times.append((time.perf_counter() - t0) * 1000.0)
    arr = np.asarray(times, dtype=np.float64)
    return {
        "n_members": len(sessions),
        "p50_ms": round(float(np.percentile(arr, 50)), 4),
        "p95_ms": round(float(np.percentile(arr, 95)), 4),
        "p99_ms": round(float(np.percentile(arr, 99)), 4),
    }


def _manifest_onnx_files(manifest_path: str) -> List[str]:
    with open(manifest_path, encoding="utf-8") as f:
        m = json.load(f)
    return [mem["onnx_file"] for mem in m.get("members", [])]


def _repo_rel(path: str, repo_root: str) -> str:
    try:
        rel = os.path.relpath(os.path.abspath(path), os.path.abspath(repo_root))
        if not rel.startswith(".."):
            return rel.replace("\\", "/")
    except ValueError:
        pass
    return os.path.abspath(path).replace("\\", "/")


def run_full_training_and_release_gate(
    artifacts_dir: str,
    unity_streaming_dir: str,
    unity_logs_dir: str | None = None,
    unity_sweep_csv: str | None = None,
    seed: int = 42,
) -> Dict:
    t_total = time.perf_counter()
    configure_cpu_torch(max_threads=1)
    os.makedirs(artifacts_dir, exist_ok=True)
    os.makedirs(unity_streaming_dir, exist_ok=True)
    repo_root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

    # Phase 4: SOTA 5-member Tactical Response ResSwiGLU Ensemble
    t0 = time.perf_counter()
    tac_metrics = train_and_export_tactical_response(
        output_dir=artifacts_dir, unity_logs_dir=unity_logs_dir, seed=seed
    )
    tac_onnx_files = _manifest_onnx_files(tac_metrics["manifest_path"])
    tac_latency = benchmark_ensemble_onnx_latency_ms(
        [os.path.join(artifacts_dir, fn) for fn in tac_onnx_files], input_dim=22
    )
    t_tac = time.perf_counter() - t0

    # Phase 5a: M02 monotonic calibration tables
    t0 = time.perf_counter()
    m02_metrics = calibrate_m02_tables(
        output_dir=artifacts_dir, unity_sweep_csv=unity_sweep_csv, seed=seed + 160
    )
    t_m02 = time.perf_counter() - t0

    # Phase 5b: SOTA 5-member M01 ResSwiGLU Pace Ensemble + M03 H=3 rollout validation
    t0 = time.perf_counter()
    m01_metrics = train_and_export_m01_ensemble(
        output_dir=artifacts_dir, m02_table_path=m02_metrics["table_path"], seed=seed + 59
    )
    m01_onnx_files = _manifest_onnx_files(m01_metrics["manifest_path"])
    m01_latency = benchmark_ensemble_onnx_latency_ms(
        [os.path.join(artifacts_dir, fn) for fn in m01_onnx_files], input_dim=16
    )
    t_m01 = time.perf_counter() - t0

    # T06 Release Gate checks (strictly enforced before deploying to Unity!)
    gates: List[Dict] = [
        {
            "gate": "tactical_neural_beats_or_matches_template_nll",
            "passed": tac_metrics["neural_holdout"]["nll"] <= tac_metrics["template_holdout"]["nll"],
            "detail": f"neural_nll={tac_metrics['neural_holdout']['nll']} vs template_nll={tac_metrics['template_holdout']['nll']}",
        },
        {
            "gate": "tactical_calibration_ece_under_0_08",
            "passed": tac_metrics["neural_holdout"]["ece"] <= 0.08,
            "detail": f"ece={tac_metrics['neural_holdout']['ece']} (template={tac_metrics['template_holdout']['ece']})",
        },
        {
            "gate": "tactical_ood_epistemic_js_rises",
            "passed": tac_metrics["ood_mean_epistemic_js"] > tac_metrics["holdout_mean_epistemic_js"],
            "detail": f"ood_js={tac_metrics['ood_mean_epistemic_js']} vs id_js={tac_metrics['holdout_mean_epistemic_js']}",
        },
        {
            "gate": "tactical_onnx_and_json_parity_under_1e-5",
            "passed": max(tac_metrics["onnx_parity_max_diff"], tac_metrics["json_parity_max_diff"]) < 1e-5,
            "detail": f"onnx={tac_metrics['onnx_parity_max_diff']:.2e}, json={tac_metrics['json_parity_max_diff']:.2e}",
        },
        {
            "gate": "tactical_ensemble_cpu_p99_under_2ms",
            "passed": tac_latency["p99_ms"] < 2.0,
            "detail": f"{tac_latency['n_members']}x_p99={tac_latency['p99_ms']}ms",
        },
        {
            "gate": "m02_monotonic_calibration",
            "passed": bool(m02_metrics["monotonic_verified"]),
            "detail": f"tables={m02_metrics['num_tables']}, driver={m02_metrics['driver_version']}",
        },
        {
            "gate": "m01_1step_beats_rolling_baseline",
            "passed": m01_metrics["holdout_1step"]["m01_mae_norm"] <= m01_metrics["holdout_1step"]["rolling_mae_norm"],
            "detail": f"m01={m01_metrics['holdout_1step']['m01_mae_norm']} vs rolling={m01_metrics['holdout_1step']['rolling_mae_norm']}",
        },
        {
            "gate": "m01_3step_beats_rolling_baseline",
            "passed": m01_metrics["multistep_rollout_H3"]["m01_mae_s_by_step"][-1] <= m01_metrics["multistep_rollout_H3"]["rolling_baseline_mae_s_by_step"][-1],
            "detail": f"step3 m01={m01_metrics['multistep_rollout_H3']['m01_mae_s_by_step'][-1]}s vs rolling={m01_metrics['multistep_rollout_H3']['rolling_baseline_mae_s_by_step'][-1]}s",
        },
        {
            "gate": "m01_uncertainty_coverage_sane",
            "passed": 0.80 <= m01_metrics["holdout_1step"]["coverage_90"] <= 0.96,
            "detail": f"coverage_90={m01_metrics['holdout_1step']['coverage_90']} (var_scale={m01_metrics['variance_scale']})",
        },
        {
            "gate": "m01_ood_disagreement_rises",
            "passed": m01_metrics["holdout_1step"]["ood_mean_disagreement"] > m01_metrics["holdout_1step"]["mean_disagreement"],
            "detail": f"ood={m01_metrics['holdout_1step']['ood_mean_disagreement']} vs id={m01_metrics['holdout_1step']['mean_disagreement']}",
        },
        {
            "gate": "m01_onnx_and_json_parity_under_1e-5",
            "passed": max(m01_metrics["onnx_parity_max_diff"], m01_metrics["json_parity_max_diff"]) < 1e-5,
            "detail": f"onnx={m01_metrics['onnx_parity_max_diff']:.2e}, json={m01_metrics['json_parity_max_diff']:.2e}",
        },
        {
            "gate": "m01_ensemble_cpu_p99_under_5ms",
            "passed": m01_latency["p99_ms"] < 5.0,
            "detail": f"{m01_latency['n_members']}x_p99={m01_latency['p99_ms']}ms",
        },
    ]

    all_passed = all(g["passed"] for g in gates)
    deployed_files = []
    if all_passed:
        files_to_deploy = [
            "tactical_response_manifest.json",
            "m02_pace_table.json",
            "m01_pace_ensemble_manifest.json",
        ]
        for fname in files_to_deploy:
            src = os.path.join(artifacts_dir, fname)
            dst = os.path.join(unity_streaming_dir, fname)
            if os.path.exists(src):
                shutil.copy2(src, dst)
                deployed_files.append(_repo_rel(dst, repo_root))

    tac_metrics = {**tac_metrics, "manifest_path": _repo_rel(tac_metrics["manifest_path"], repo_root)}
    m02_metrics = {**m02_metrics, "table_path": _repo_rel(m02_metrics["table_path"], repo_root)}
    m01_metrics = {**m01_metrics, "manifest_path": _repo_rel(m01_metrics["manifest_path"], repo_root)}

    report = {
        "release_approved": all_passed,
        "runtime_s": {
            "tactical": round(t_tac, 2),
            "m02": round(t_m02, 2),
            "m01": round(t_m01, 2),
            "total": round(time.perf_counter() - t_total, 2),
        },
        "gates": gates,
        "tactical_response": {**tac_metrics, "cpu_latency_ensemble": tac_latency},
        "m02_calibration": m02_metrics,
        "m01_pace_ensemble": {**m01_metrics, "cpu_latency_ensemble": m01_latency},
        "deployed_to_unity": deployed_files,
    }
    report_path = os.path.join(artifacts_dir, "release_gate_report.json")
    with open(report_path, "w", encoding="utf-8") as f:
        json.dump(report, f, indent=2)
    return report


if __name__ == "__main__":
    py_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    repo_root = os.path.dirname(py_root)
    artifacts = os.path.join(py_root, "artifacts")
    unity_streaming = os.path.join(repo_root, "Unity", "Assets", "StreamingAssets", "AIModels")
    unity_logs = os.path.join(repo_root, "Unity", "Logs")
    sweep_csv = os.path.join(py_root, "calibration", "ai_pace_sweep.csv")

    rep = run_full_training_and_release_gate(
        artifacts_dir=artifacts,
        unity_streaming_dir=unity_streaming,
        unity_logs_dir=unity_logs,
        unity_sweep_csv=sweep_csv,
    )
    rt = rep["runtime_s"]
    print(f"Release approved: {rep['release_approved']} (total={rt['total']}s | tac={rt['tactical']}s, m02={rt['m02']}s, m01={rt['m01']}s)")
    for g in rep["gates"]:
        status = "PASS" if g["passed"] else "FAIL"
        print(f"  [{status}] {g['gate']}: {g['detail']}")
    print(f"Deployed {len(rep['deployed_to_unity'])} artifacts to {unity_streaming}")
