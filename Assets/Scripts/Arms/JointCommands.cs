using UnityEngine;

public enum ArmSide { Left, Right }


public class JpointCommands : MonoBehaviour
{
    [System.Serializable] public enum Axis { X, Y, Z }
    public ArmSide side = ArmSide.Left;

    [Header("Robot joints in order (Link1..Link6)")]
    public Transform[] links = new Transform[6];

    [Header("Per-joint local hinge axis")]
    public Axis[] hingeAxis = { Axis.Y, Axis.Z, Axis.Z, Axis.Y, Axis.X, Axis.Z };

    [Header("Angle mapping (deg)")]
    public float[] zeroOffsetDeg = { 0, 0, 0, 0, 0, 0 };
    public int[] sign = { -1, -1, -1, -1, -1, 1 };

    [Header("Joint Limits (deg)")]
    public bool useLimits = true;
    public float[] minDeg = { -110, -35, -120, -180, -200, -360 };
    public float[] maxDeg = { 160, 70, 60, 180, 30, 360 };

    [Header("Motion Settings")]
    [Tooltip("How quickly to follow new data (0=lazy, 1=snappy)")]
    [Range(0.01f, 1f)] public float followSmooth = 0.15f;
    //[Tooltip("Global move speed cap (deg/sec)")]
    //public float UnityJSpeed = 180f;
    [Header("Per-Joint Maximum Velocity (deg/sec)")]
    public float[] jointMaxSpeedDeg = { 60f, 60f, 60f, 60f, 60f, 60f };

    [HideInInspector] public int CurrentMode = 1; // default Mode 1



    // internal storage
    private Quaternion[] initLocalRot;
    private Vector3[] axisLocal;
    private float[] currentAngles;
    private float[] targetAngles;
    private float[] filteredAngles;



    /*public void SetMode(int mode)
    {
        CurrentMode = mode;
        Debug.Log($"[Joints] Mode set to {CurrentMode}"); // <-- prints mode


        // Example: change followSmooth or max speed depending on mode
        if (CurrentMode == 1)
        {
            // Mode 1: robot → Unity (follow published targets)
            followSmooth = 1f;
            // maybe increase jointMaxSpeedDeg temporarily
            for (int i = 0; i < jointMaxSpeedDeg.Length; i++)
                jointMaxSpeedDeg[i] = 80f; // max speed
        }
        else if (CurrentMode == 2)
        {
            // Mode 2: Unity → robot (synchronize speed)
            followSmooth = 1f; // smoother movement
                                  // set realistic per-joint limits
            jointMaxSpeedDeg = new float[] { 60f, 20f, 20f, 20f, 20f, 20f };
        }

        Debug.Log($"[Joints] Mode set to {CurrentMode}");
    }*/
    public void SetMode(int mode)
    {
        CurrentMode = mode;
        Debug.Log($"[Joints-{side}] Mode set to {CurrentMode}");

        if (CurrentMode == 1)
        {
            followSmooth = 1f;

            if (side == ArmSide.Left)
                jointMaxSpeedDeg = new float[] { 80f, 80f, 80f, 80f, 80f, 80f };
            else // right arm
                jointMaxSpeedDeg = new float[] { 80f, 80f, 80f, 80f, 80f, 80f };
        }
        else if (CurrentMode == 2)
        {
            followSmooth = 1f;

            if (side == ArmSide.Left)
                jointMaxSpeedDeg = new float[] { 40f, 20f, 20f, 20f, 20f, 20f };
            else // right arm
                jointMaxSpeedDeg = new float[] { 60f, 20f, 30f, 40f, 40f, 20f };
        }

        Debug.Log($"[Joints-{side}] Mode set to {CurrentMode} | Speeds: {string.Join(",", jointMaxSpeedDeg)}");
    }


    public float[] GetCurrentAnglesDegCopy()
    {
        var copy = new float[currentAngles.Length];
        for (int i = 0; i < currentAngles.Length; i++)
            copy[i] = currentAngles[i];
        return copy;
    }
        

    public float[] GetTargetAnglesDegCopy()
    {
        var copy = new float[targetAngles.Length];
        for (int i = 0; i < targetAngles.Length; i++)
            copy[i] = targetAngles[i];
        return copy;
    }



    void Awake()
    {
        int n = links.Length;
        initLocalRot = new Quaternion[n];
        axisLocal = new Vector3[n];
        currentAngles = new float[n];
        targetAngles = new float[n];
        filteredAngles = new float[n];

        for (int i = 0; i < n; i++)
        {
            initLocalRot[i] = links[i].localRotation;
            axisLocal[i] = ToAxis(hingeAxis[i]);
        }
    }



    Vector3 ToAxis(Axis a) =>
        a == Axis.X ? Vector3.right : (a == Axis.Y ? Vector3.up : Vector3.forward);

    // Called when new MQTT data arrives
    public void SetJointAnglesDeg(float[] J, float speedDegPerSec = 40f)
    {
        if (J == null || J.Length < links.Length) return;

        for (int i = 0; i < links.Length; i++)
        {
            float ang = zeroOffsetDeg[i] + sign[i] * J[i];
            if (useLimits) ang = Mathf.Clamp(ang, minDeg[i], maxDeg[i]);
            targetAngles[i] = ang;
        }
    }

    void Update()
    {
        /*for (int i = 0; i < links.Length; i++)
        {
            // 1️ Low-pass filter incoming target to smooth network jumps
            filteredAngles[i] = Mathf.Lerp(filteredAngles[i], targetAngles[i], followSmooth);

            // 2️ Limit rotation speed for physical realism
            //currentAngles[i] = Mathf.MoveTowards(currentAngles[i], filteredAngles[i], UnityJSpeed * Time.deltaTime);
            currentAngles[i] = Mathf.MoveTowards(
                currentAngles[i],
                filteredAngles[i],
                jointMaxSpeedDeg[i] * Time.deltaTime
            );

            // 3️ Apply rotation
            links[i].localRotation = initLocalRot[i] * Quaternion.AngleAxis(currentAngles[i], axisLocal[i]);
        }*/
        for (int i = 0; i < links.Length; i++)
        {
            filteredAngles[i] = Mathf.Lerp(filteredAngles[i], targetAngles[i], followSmooth);

            float speed = (CurrentMode == 1) ? jointMaxSpeedDeg[i] * 2f : jointMaxSpeedDeg[i];
            currentAngles[i] = Mathf.MoveTowards(currentAngles[i], filteredAngles[i], speed * Time.deltaTime);

            links[i].localRotation = initLocalRot[i] * Quaternion.AngleAxis(currentAngles[i], axisLocal[i]);
        }
    }
}
