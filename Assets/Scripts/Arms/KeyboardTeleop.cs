using UnityEngine;

public class KeyboardTeleop : MonoBehaviour
{
    [Header("Refs")]
    public JpointCommands robot;
    public MqttBridge mqtt;

    [Header("Teleop")]
    public float baseRateDps = 90f;
    public float coarseMultiplier = 3f;
    public float fineMultiplier   = 0.3f;

    [Range(0f, 60f)] public float streamHz = 15f;

    [Header("Key Map (per-joint + / -)")]
    public KeyCode[] increaseKeys = { KeyCode.D, KeyCode.W, KeyCode.E, KeyCode.R, KeyCode.T, KeyCode.Y };
    public KeyCode[] decreaseKeys = { KeyCode.A, KeyCode.S, KeyCode.Q, KeyCode.F, KeyCode.G, KeyCode.H };

    [Header("Utility")]
    public bool logAngles = true;
    public bool requireSeedBeforePublish = true;  // <-- gate publishing until we have the real pose

    // internal
    float[] workAngles = new float[6];
    float nextPublish;
    bool  anyChangeThisFrame;
    float currentRateDps;
    bool  seededFromRobot = false;

    void Start()
    {
        if (robot == null)
        {
            Debug.LogError("[Teleop] Robot (JpointCommands) not assigned.");
            enabled = false;
            return;
        }

        // Try to seed immediately; if not yet available, we'll try again in Update.
        TrySeedFromRobot();

        // If we couldn’t seed yet, DO NOT push zeros into the robot here.
        // We'll wait until we seed, or the user presses R to resync (or we allow publishing without seed).
        if (seededFromRobot)
            robot.SetJointAnglesDeg(workAngles, 90f);
        else
            Debug.Log("[Teleop] No seed yet (waiting for robot pose).");
    }

    void TrySeedFromRobot()
    {
        try
        {
            // Prefer targets (what Unity is aiming at). Fall back to current if needed.
            float[] pose = robot.GetTargetAnglesDegCopy();
            if (pose == null || pose.Length < 6)
                pose = robot.GetCurrentAnglesDegCopy();

            if (pose != null && pose.Length >= 6)
            {
                for (int i = 0; i < 6; i++) workAngles[i] = pose[i];
                seededFromRobot = true;
                if (logAngles)
                    Debug.Log($"[Teleop] Seeded from robot pose: [{string.Join(", ", System.Array.ConvertAll(workAngles, a => a.ToString("F1")))}]");
            }
        }
        catch { /* ignore and retry next frame */ }
    }

    void Update()
    {
        // Allow manual resync at any time
        if (Input.GetKeyDown(KeyCode.R))
        {
            TrySeedFromRobot();
            if (seededFromRobot)
            {
                robot.SetJointAnglesDeg(workAngles, 90f);
                Debug.Log("[Teleop] Resynced from robot pose.");
            }
        }

        // If we require a seed and don't have it yet, don't accept input or publish
        if (requireSeedBeforePublish && !seededFromRobot)
        {
            TrySeedFromRobot();
            if (!seededFromRobot) return;  // still waiting; skip rest of Update
            // got it this frame:
            robot.SetJointAnglesDeg(workAngles, 90f);
        }

        anyChangeThisFrame = false;

        // rate with modifiers
        currentRateDps = baseRateDps;
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
            currentRateDps *= coarseMultiplier;
        else if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
            currentRateDps *= fineMultiplier;

        float step = currentRateDps * Time.deltaTime;

        // per-joint nudges (incremental on top of workAngles)
        for (int j = 0; j < 6; j++)
        {
            if (Input.GetKey(increaseKeys[j])) { workAngles[j] += step; anyChangeThisFrame = true; }
            if (Input.GetKey(decreaseKeys[j])) { workAngles[j] -= step; anyChangeThisFrame = true; }
        }

        if (anyChangeThisFrame)
        {
            // update Unity rig
            robot.SetJointAnglesDeg(workAngles, currentRateDps);
            if (logAngles)
                Debug.Log($"Teleop targets: [{string.Join(", ", System.Array.ConvertAll(workAngles, a => a.ToString("F1")))}], speed_dps={currentRateDps:F1}");
        }

        // Periodic publish to real robot (absolute angles)
        if (streamHz > 0f && mqtt != null && Time.time >= nextPublish)
        {
            // if we require seed, ensure we don't publish zeros
            if (!requireSeedBeforePublish || seededFromRobot)
            {
                nextPublish = Time.time + 1f / streamHz;
                mqtt.PublishCommand(workAngles, currentRateDps);
            }
        }

        // Zero pose (explicit)
        if (Input.GetKeyDown(KeyCode.Z))
        {
            for (int i = 0; i < workAngles.Length; i++) workAngles[i] = 0f;
            robot.SetJointAnglesDeg(workAngles, currentRateDps);
            if (mqtt != null) mqtt.PublishCommand(workAngles, currentRateDps);
            Debug.Log("Teleop: zero pose sent.");
        }

        if (Input.GetKeyDown(KeyCode.C))
        {
            var pose = robot.GetCurrentAnglesDegCopy();
            Debug.Log($"COPY ME → [{string.Join(", ", pose)}]");
        }

    }
}
