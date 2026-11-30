using UnityEngine;
public static class ShotCam
{
    public static string Place(float yaw, float dist, float h)
    {
        var car = GameObject.Find("F1_Car_2_Blue").transform;
        var go = GameObject.Find("ShotCam"); if (go == null) go = new GameObject("ShotCam");
        go.hideFlags = HideFlags.DontSave;
        var cam = go.GetComponent<Camera>(); if (cam == null) cam = go.AddComponent<Camera>();
        cam.fieldOfView = 35f;
        Vector3 c = car.position + car.up * 0.35f;
        go.transform.position = c + Quaternion.AngleAxis(yaw, car.up) * car.forward * dist + car.up * h;
        go.transform.LookAt(c);
        return go.transform.position.ToString();
    }
    public static string Remove() { var g = GameObject.Find("ShotCam"); if (g) Object.DestroyImmediate(g); return "ok"; }
}
