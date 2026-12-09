using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.CameraSystem
{
    /// <summary>
    /// First-person view for the main camera (press P). Runs after <see cref="F1ChaseCamera"/>
    /// and overrides its pose while active using the driver's helmet in the cockpit.
    /// Follows whichever car the chase camera is targeting (tower click).
    /// </summary>
    [DefaultExecutionOrder(500)]
    [RequireComponent(typeof(Camera))]
    public class FirstPersonCameraMode : MonoBehaviour
    {
        public KeyCode toggleKey = KeyCode.P;
        public bool active;

        [Header("Cockpit")]
        public Vector3 cockpitEyeOffset = new Vector3(0f, 0.12f, 0.02f); // from the helmet centre, car space
        public Vector3 cockpitFallbackEye = new Vector3(0f, 0.68f, 0.05f);

        [Header("Lens")]
        public float fov = 78f;
        public float nearClip = 0.03f;
        public float pitchDown = 3f;      // slight downward tilt so the road fills the view

        private Camera _cam;
        private F1ChaseCamera _chase;
        private float _defaultNear;

        public static FirstPersonCameraMode AttachToMainChaseCamera()
        {
            foreach (F1ChaseCamera chase in FindObjectsByType<F1ChaseCamera>())
            {
                if (chase.isSecondaryCamera) continue;
                var existing = chase.GetComponent<FirstPersonCameraMode>();
                return existing != null ? existing : chase.gameObject.AddComponent<FirstPersonCameraMode>();
            }
            return null;
        }

        private void Awake()
        {
            _cam = GetComponent<Camera>();
            _chase = GetComponent<F1ChaseCamera>();
            _defaultNear = _cam.nearClipPlane;
        }

        private void Update()
        {
            if (GameInput.Down(toggleKey)) SetActive(!active);
        }

        public void SetActive(bool on)
        {
            if (active == on) return;
            active = on;
            _cam.nearClipPlane = active ? nearClip : _defaultNear;
            if (_chase != null) _chase.OnFirstPersonChanged(active);
        }

        private void LateUpdate()
        {
            if (!active) return;
            F1CarController car = _chase != null ? _chase.ActiveTarget : null;
            if (car == null) return;

            Transform t = car.transform;
            Vector3 eye = car.driverHelmetMesh != null
                ? car.driverHelmetMesh.position + t.TransformVector(cockpitEyeOffset)
                : t.TransformPoint(cockpitFallbackEye);

            transform.SetPositionAndRotation(eye, t.rotation * Quaternion.Euler(pitchDown, 0f, 0f));
            _cam.fieldOfView = fov;
        }

        private void OnDisable()
        {
            if (_cam != null) _cam.nearClipPlane = _defaultNear;
        }
    }
}
