"""Local AI service for the racing game: one JSON request per line in, one JSON reply per line out.

Unity's PythonAIClient calls this only at permitted boundaries and treats any timeout or invalid reply
as "keep the current approved setting". Replies are proposals; the game's FairnessGovernor decides.

Upgraded for v2.0 SOTA Tabular Ensembles (`schema_version = 2`, backward-compatible with v1):
- Loads approved M01 (5-member ResSwiGLU pace ensemble) + M02 (pre-indexed monotonic AI pace table) + MPC.
- Supports `predict_tactical_response` backed by the 5-member ResSwiGLU tactical ensemble with epistemic JS divergence.

Run:  python -m ai_service.server      (from the Python/ folder)
Listens on 127.0.0.1 only. Nothing is uploaded anywhere.
"""
import json
import math
import os
import socketserver

import numpy as np

SCHEMA = 1
SERVICE = "adaptive-racing-ai"
VERSION = "2.0.0"
HOST, PORT = "127.0.0.1", 47800

_ARTIFACTS_DIR = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "artifacts")
_DIFF_GRID = np.linspace(0.0, 1.0, 51, dtype=np.float64)
_RUNTIME_CACHE = None


def _load_runtime():
    global _RUNTIME_CACHE
    if _RUNTIME_CACHE is not None:
        return _RUNTIME_CACHE
    rt = {"m01": None, "m02_index": {}, "tactical": None}
    try:
        import onnxruntime as ort

        m02_path = os.path.join(_ARTIFACTS_DIR, "m02_pace_table.json")
        if os.path.exists(m02_path):
            with open(m02_path, encoding="utf-8") as f:
                m02 = json.load(f)
            idx = {}
            for tbl in m02.get("tables", []):
                entries = tbl["entries"]
                xs = np.asarray([e["difficulty"] for e in entries], dtype=np.float64)
                ys = np.asarray([e["expected_lap_s"] for e in entries], dtype=np.float64)
                idx[(tbl["track_id"], tbl["traffic_mode"])] = (xs, ys, float(tbl["reference_lap_s"]))
            rt["m02_index"] = idx

        m01_path = os.path.join(_ARTIFACTS_DIR, "m01_pace_ensemble_manifest.json")
        if os.path.exists(m01_path):
            with open(m01_path, encoding="utf-8") as f:
                m = json.load(f)
            sessions = [
                (ort.InferenceSession(os.path.join(_ARTIFACTS_DIR, mem["onnx_file"]), providers=["CPUExecutionProvider"]),)
                for mem in m["members"]
            ]
            sessions = [(s[0], s[0].get_inputs()[0].name) for s in sessions]
            rt["m01"] = (
                m,
                sessions,
                np.asarray(m["feature_mean"], dtype=np.float32),
                np.maximum(np.float32(1e-6), np.asarray(m["feature_std"], dtype=np.float32)),
            )

        tac_path = os.path.join(_ARTIFACTS_DIR, "tactical_response_manifest.json")
        if os.path.exists(tac_path):
            with open(tac_path, encoding="utf-8") as f:
                tm = json.load(f)
            tsessions = []
            for mem in tm["members"]:
                s = ort.InferenceSession(os.path.join(_ARTIFACTS_DIR, mem["onnx_file"]), providers=["CPUExecutionProvider"])
                tsessions.append((s, s.get_inputs()[0].name))
            rt["tactical"] = (
                tm,
                tsessions,
                np.asarray(tm["feature_mean"], dtype=np.float32),
                np.maximum(np.float32(1e-6), np.asarray(tm["feature_std"], dtype=np.float32)),
            )
    except Exception:
        pass
    _RUNTIME_CACHE = rt
    return rt


def error(code):
    return {"ok": False, "schema": SCHEMA, "error": code}


def is_unit(x):
    return isinstance(x, (int, float)) and not isinstance(x, bool) and math.isfinite(x) and 0.0 <= x <= 1.0


def recommend(msg):
    current = msg.get("current")
    if not is_unit(current):
        return error("bad_current")
    laps = msg.get("laps") or []
    clean_times = []
    for l in laps:
        if not isinstance(l, dict):
            continue
        if l.get("mixedDifficulty") or l.get("incident") or l.get("standingStart"):
            continue
        t = l.get("lapTimeS")
        if isinstance(t, (int, float)) and math.isfinite(t) and t > 5.0:
            clean_times.append(float(t))

    rt = _load_runtime()
    if not clean_times or rt["m01"] is None or not rt["m02_index"]:
        return {
            "ok": True,
            "schema": SCHEMA,
            "difficulty": float(current),
            "uncertainty": 1.0,
            "model_version": "stub-0" if rt["m01"] is None else "hold-cold-start",
            "supported": False,
        }

    track_id = msg.get("track_id", "MonzaScaled")
    table = rt["m02_index"].get((track_id, "clean_air"))
    if table is None:
        return {
            "ok": True,
            "schema": SCHEMA,
            "difficulty": float(current),
            "uncertainty": 1.0,
            "model_version": "hold-unsupported-track",
            "supported": False,
        }

    xs_m02, ys_m02, ref_s = table
    m_man, sessions, mean_f, std_f = rt["m01"]
    norms = [t / ref_s for t in reversed(clean_times[-5:])]
    recent = [norms[i] if i < len(norms) else 0.0 for i in range(5)]
    masks = [1.0 if i < len(norms) else 0.0 for i in range(5)]
    n_eff = len(norms)
    rolling = (n_eff / (n_eff + 3.0)) * float(np.mean(norms)) + (3.0 / (n_eff + 3.0)) * 1.10
    trend = (norms[0] - norms[-1]) if n_eff >= 2 else 0.0
    var_n = float(np.std(norms)) if n_eff >= 2 else 0.03
    feat = np.array([
        *recent, *masks, rolling, np.clip(trend, -0.25, 0.25), np.clip(var_n, 0.0, 0.30),
        min(1.0, n_eff / 20.0), 0.0, 0.0,
    ], dtype=np.float32)

    is_v2 = m_man.get("schema_version", 1) >= 2
    model_in = feat[None, :] if is_v2 else np.clip((feat - mean_f) / std_f, -8.0, 8.0).astype(np.float32)[None, :]
    t_mean, t_std = float(m_man["target_mean"]), float(m_man["target_std"])

    m_means = []
    for sess, in_name in sessions:
        o = sess.run(None, {in_name: model_in})[0][0]
        m_means.append(float(o[0]) if is_v2 else float(o[0]) * t_std + t_mean)
    pred_player_s = float(np.clip(np.mean(m_means), 0.70, 1.60)) * ref_s
    disagree = float(np.std(m_means))

    # Vectorized short-horizon MPC search over difficulty grid [0..1]
    ai_grid_s = np.interp(_DIFF_GRID, xs_m02, ys_m02)
    band_err = np.maximum(0.0, np.abs(ai_grid_s - pred_player_s) - 0.25)
    costs = band_err ** 2 + 8.0 * ((_DIFF_GRID - float(current)) ** 2)
    best_d = float(_DIFF_GRID[int(np.argmin(costs))])

    return {
        "ok": True,
        "schema": SCHEMA,
        "difficulty": round(best_d, 4),
        "uncertainty": round(disagree, 5),
        "model_version": f"{m_man['model_name']}-{m_man['model_version']}",
        "supported": True,
    }


def predict_tactical(msg):
    feats = msg.get("features")
    if not isinstance(feats, list) or len(feats) != 22 or not all(isinstance(v, (int, float)) and math.isfinite(v) for v in feats):
        return error("bad_features")
    rt = _load_runtime()
    if rt["tactical"] is None:
        return error("model_unavailable")
    tm, sessions, mean_f, std_f = rt["tactical"]
    x = np.asarray(feats, dtype=np.float32)
    is_v2 = tm.get("schema_version", 1) >= 2
    model_in = x[None, :] if is_v2 else np.clip((x - mean_f) / std_f, -8.0, 8.0).astype(np.float32)[None, :]
    temp = max(0.05, float(tm["temperature"]))

    member_probs = []
    for sess, in_name in sessions:
        logits = sess.run(None, {in_name: model_in})[0][0] / temp
        logits = logits - np.max(logits)
        p = np.exp(logits)
        member_probs.append(p / p.sum())
    mp = np.asarray(member_probs, dtype=np.float64)
    p_mean = np.mean(mp, axis=0)
    p_clip = np.clip(mp, 1e-7, 1.0)
    pm_clip = np.clip(p_mean, 1e-7, 1.0)
    epistemic_js = float(max(0.0, -np.sum(pm_clip * np.log(pm_clip)) + np.mean(np.sum(p_clip * np.log(p_clip), axis=-1))))

    return {
        "ok": True,
        "schema": SCHEMA,
        "probabilities": [round(float(v), 6) for v in p_mean],
        "epistemic_js": round(epistemic_js, 6),
        "model_version": tm["model_version"],
        "supported": epistemic_js <= float(tm.get("max_epistemic_js", 0.25)),
    }


def handle(msg):
    if not isinstance(msg, dict):
        return error("bad_request")
    if msg.get("schema") != SCHEMA:
        return error("schema_mismatch")
    kind = msg.get("type")
    if kind == "ping":
        return {"ok": True, "schema": SCHEMA, "service": SERVICE, "version": VERSION}
    if kind == "recommend_difficulty":
        return recommend(msg)
    if kind == "predict_tactical_response":
        return predict_tactical(msg)
    return error("unknown_type")


def handle_line(line):
    try:
        msg = json.loads(line)
    except (ValueError, UnicodeDecodeError):
        reply = error("bad_json")
    else:
        reply = handle(msg)
    return (json.dumps(reply) + "\n").encode("utf-8")


class Handler(socketserver.StreamRequestHandler):
    def handle(self):
        for line in self.rfile:
            self.wfile.write(handle_line(line))


def make_server(host=HOST, port=PORT):
    socketserver.ThreadingTCPServer.allow_reuse_address = True
    return socketserver.ThreadingTCPServer((host, port), Handler)


if __name__ == "__main__":
    with make_server() as server:
        print(f"{SERVICE} {VERSION} listening on {HOST}:{PORT}")
        server.serve_forever()
