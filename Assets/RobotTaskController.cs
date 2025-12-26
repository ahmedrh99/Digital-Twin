using UnityEngine;
using System;

public class RobotKeyboardTargets : MonoBehaviour
{
    [Header("References")]
    public JpointCommands robot;
    public MqttBridge mqtt;

    [Header("Publish Rate (Hz)")]
    public float publishHz = 15f;

    [Header("Motion Settings")]
    public float angleToleranceDeg = 0.25f; // close enough to target

    [System.Serializable]
    public class PoseData
    {
        public string name;
        public float[] joints = new float[6];
        public int pump;  // 1 = suction ON, 0 = suction OFF

    }

    private PoseData[] poses;
    private float[] currentTarget;
    private bool moving = false;
    private float nextPublish;
    private int currentPoseIndex = -1;

    // Timing
    private float movementStartTime;
    private float elapsedTime;

    void Awake()
    {
        poses = new PoseData[]
        {
            new PoseData { name="Lane1 Pick",    joints=new float[]{-4.8f, 21.8f, 58.4f, 0.0f, -108.5f, 0.0f}, pump=1 },
            new PoseData { name="Lane2 Pick",    joints=new float[]{-4.5f, 20.6f, 54.7f, 0.0f, -89.9f, 0.0f}, pump=1 },
            new PoseData { name="Lane3 Pick",    joints=new float[]{ -3.3f, 18.4f, 41.7f, 0, -76.3f, 0 }, pump=1 },
            new PoseData { name="Lane4 Pick",    joints=new float[]{ 16, -18, 22, 0, 15, 0 }, pump=1 },
            new PoseData { name="Lane5 Pick",    joints=new float[]{ 18, -16, 20, 0, 15, 0 }, pump=0 },


            new PoseData { name="Conveyor Drop", joints=new float[]{  0, -35, 40, 0, 20, 0 }, pump=0 },

            // ⬇️ Gripper ON during pick-off from AGV
            new PoseData { name="AGV Pick",      joints=new float[]{ -46, 54, -30, 0, -18, 0 }, pump=1 },

            // ⬇️ Gripper OFF during drop onto AGV
            new PoseData { name="AGV Drop",      joints=new float[]{ -12, -12, 18, 0,  5, 0 }, pump=0 },
        };

    }

    void Update()
    {
        CheckKeyInputs();

        if (moving && currentTarget != null)
        {
            robot.SetJointAnglesDeg(currentTarget, 0.5f);
            PublishContinuous();
            CheckIfReachedTarget();
        }
    }

    void CheckKeyInputs()
    {
        for (int i = 0; i < poses.Length; i++)
        {
            if (Input.GetKeyDown((i + 1).ToString()))
                SetPose(i);
        }
    }

    void SetPose(int index)
    {
        if (index < 0 || index >= poses.Length) return;

        currentPoseIndex = index;  // store which pose we selected


        currentTarget = poses[index].joints;
        moving = true;

        movementStartTime = Time.time; // Start timer

        Debug.Log($"➡ Moving to: {poses[index].name}");
    }

    void PublishContinuous()
    {
        if (mqtt == null || currentTarget == null) return;

        if (Time.time >= nextPublish)
        {
            nextPublish = Time.time + 1f / publishHz;
            //mqtt.PublishCommand(currentTarget, 20f);
            mqtt.PublishCommandExtended(currentTarget, poses[currentPoseIndex].pump, 30f);


            var grip = robot.GetComponentInChildren<GripperSuction>();
            if (grip != null)
                grip.SetPump(poses[currentPoseIndex].pump);

        }
    }

    void CheckIfReachedTarget()
    {
        float[] current = robot.GetCurrentAnglesDegCopy();
        float[] target = robot.GetTargetAnglesDegCopy();

        if (current == null || target == null) return;

        for (int i = 0; i < current.Length; i++)
        {
            if (Mathf.Abs(current[i] - target[i]) > angleToleranceDeg)
            {
                return; // Still moving
            }
        }

        // ✔ Movement Finished
        moving = false;
        elapsedTime = Time.time - movementStartTime;

        Debug.Log($"✔ Reached target in {elapsedTime:F2} seconds");

        // Optional: Publish "robot idle" state later
    }

}
