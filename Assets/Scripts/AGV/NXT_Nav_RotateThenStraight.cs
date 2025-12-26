using UnityEngine;
using UnityEngine.AI;
using System;
using System.IO;

// =================================================
// JSON DATA CLASSES
// =================================================
[Serializable]
public class AGVOperation
{
    public string name;
    public string duration;
    public float[] position;
}

[Serializable]
public class AGVRobot
{
    public string robotId;
    public AGVOperation[] operations;
}

[Serializable]
public class AGVOperationRoot
{
    public AGVRobot[] robots;
}

// =================================================
// MAIN CONTROLLER
// =================================================
public class NXT_Nav_RotateThenStraight : MonoBehaviour
{
    // =================================================
    // INSPECTOR (UNCHANGED PARAMETERS)
    // =================================================
    [Header("Navigation")]
    public NavMeshAgent agent;
    public float stopDistance = 0.25f;

    [Header("Driving (Unity + Robot)")]
    public WheelCollider leftWheel;
    public WheelCollider rightWheel;
    public float driveSpeed = 0.5f;
    public float motorTorqueScale = 3f;

    [Header("Path Behaviour")]
    public float reAlignAngle = 10f;

    [Header("Final Heading")]
    public Vector3 finalHeadingWorld = Vector3.right;
    public bool doFinalAlign = true;

    [Header("Unity Visual Yaw PD")]
    public float visualYawToleranceDeg = 5f;
    public float yawKp = 1.5f;
    public float yawKd = 0.1f;
    public float maxYawRate = 180f;

    [Header("JSON File Name")]
    public string jsonFileName = "AGV_Operations.json";

    // =================================================
    // INTERNAL
    // =================================================
    private Rigidbody rb;

    private enum MoveState { Idle, RotatingToPath, MovingStraight, FinalAlign }
    private MoveState state = MoveState.Idle;

    private AGVOperationRoot opData;
    private AGVOperation currentOp;

    private bool rotationCommandSent = false;
    private bool visualYawLocked = false;
    private float visualTargetYawDeg = 0f;
    private float lastYawErr = 0f;

    // =================================================
    // AGV HEALTH
    // =================================================
    public bool IsDown { get; private set; } = false;

    // =================================================
    // UNITY LIFECYCLE
    // =================================================
    void Start()
    {
        rb = GetComponent<Rigidbody>();
        rb.useGravity = false;
        rb.isKinematic = true;

        agent.updateRotation = false;
        agent.updatePosition = false;
        agent.isStopped = true;

        StopMotors();
        LoadJSON();

        Debug.Log("[AGV] Initialized (FULL CONTROL LOGIC RESTORED)");
    }

    void FixedUpdate()
    {
        // 🔴 HARD FAULT STOP
        if (IsDown)
        {
            ForceStop();
            return;
        }

        var ctrl = NXT_BT_DriveController.Instance;

        // 🔴 SONAR HARD STOP
        if (ctrl != null && ctrl.IsConnected && ctrl.ObstacleTooClose)
        {
            StopMotors();
            rb.isKinematic = true;
            agent.isStopped = true;
            return;
        }

        if (!agent.enabled || !agent.isOnNavMesh)
            return;

        agent.isStopped = false;

        switch (state)
        {
            case MoveState.Idle: break;
            case MoveState.RotatingToPath: HandleRotateToPath(); break;
            case MoveState.MovingStraight: HandleMoveStraight(); break;
            case MoveState.FinalAlign: HandleFinalAlign(); break;
        }

        agent.nextPosition = rb.position;
    }

    // =================================================
    // DOWN / UP
    // =================================================
    public void SetDown(bool down)
    {
        if (IsDown == down) return;
        IsDown = down;
        ForceStop();
    }

    void ForceStop()
    {
        StopMotors();
        rb.isKinematic = true;
        agent.isStopped = true;
        state = MoveState.Idle;
        rotationCommandSent = false;
        ResetVisualYawLock();
    }

    // =================================================
    // OPERATION CONTROL
    // =================================================
    public void StartOperationByName(string name)
    {
        if (IsDown || opData == null) return;

        for (int i = 0; i < opData.robots[0].operations.Length; i++)
        {
            if (opData.robots[0].operations[i].name == name)
            {
                StartOperation(i);
                return;
            }
        }
    }

    void StartOperation(int index)
    {
        currentOp = opData.robots[0].operations[index];

        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;

        Vector3 target = new Vector3(
            currentOp.position[0],
            currentOp.position[1],
            currentOp.position[2]
        );

        agent.SetDestination(target);
        agent.isStopped = false;

        rotationCommandSent = false;
        ResetVisualYawLock();

        rb.isKinematic = true;
        state = MoveState.RotatingToPath;

        Debug.Log($"[AGV] START → {currentOp.name}");
    }

    // =================================================
    // STATE HANDLERS (RESTORED)
    // =================================================
    void HandleRotateToPath()
    {
        rb.isKinematic = true;
        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;

        Vector3 dir = agent.steeringTarget - transform.position;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.001f) return;
        dir.Normalize();

        var ctrl = NXT_BT_DriveController.Instance;

        if (!visualYawLocked)
        {
            visualTargetYawDeg = YawFromDirection(dir);
            visualYawLocked = true;
            lastYawErr = 0f;

            float currentYaw = rb.rotation.eulerAngles.y;
            float deltaYaw = Mathf.DeltaAngle(currentYaw, visualTargetYawDeg);

            if (ctrl != null && ctrl.IsConnected && !ctrl.IsRotating && !rotationCommandSent)
            {
                ctrl.StartEncoderRotate(deltaYaw);
                rotationCommandSent = true;
            }
        }

        bool visualDone = VisualRotateToLockedYaw_PD(Time.fixedDeltaTime);
        bool robotDone = (ctrl == null || !ctrl.IsConnected || !ctrl.IsRotating);

        if (visualDone && robotDone)
        {
            rotationCommandSent = false;
            ResetVisualYawLock();
            rb.isKinematic = false;
            state = MoveState.MovingStraight;
        }
    }

    void HandleMoveStraight()
    {
        rb.isKinematic = false;

        if (agent.remainingDistance < stopDistance)
        {
            StopMotors();
            rb.isKinematic = true;
            state = doFinalAlign ? MoveState.FinalAlign : MoveState.Idle;
            return;
        }

        Vector3 dir = agent.steeringTarget - transform.position;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.001f) return;
        dir.Normalize();

        float angle = Vector3.SignedAngle(transform.forward, dir, Vector3.up);

        if (Mathf.Abs(angle) > reAlignAngle)
        {
            StopMotors();
            rb.isKinematic = true;
            rotationCommandSent = false;
            ResetVisualYawLock();
            state = MoveState.RotatingToPath;
            return;
        }

        ApplyStraightCommand(driveSpeed);
    }

    void HandleFinalAlign()
    {
        rb.isKinematic = true;
        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;

        Vector3 dir = finalHeadingWorld.normalized;
        var ctrl = NXT_BT_DriveController.Instance;

        if (!visualYawLocked)
        {
            visualTargetYawDeg = YawFromDirection(dir);
            visualYawLocked = true;
            lastYawErr = 0f;

            float deltaYaw = Mathf.DeltaAngle(rb.rotation.eulerAngles.y, visualTargetYawDeg);
            if (ctrl != null && ctrl.IsConnected && !ctrl.IsRotating && !rotationCommandSent)
            {
                ctrl.StartEncoderRotate(deltaYaw);
                rotationCommandSent = true;
            }
        }

        if (VisualRotateToLockedYaw_PD(Time.fixedDeltaTime) &&
            (ctrl == null || !ctrl.IsConnected || !ctrl.IsRotating))
        {
            StopMotors();
            ResetVisualYawLock();
            rotationCommandSent = false;
            state = MoveState.Idle;
        }
    }

    // =================================================
    // MOTION
    // =================================================
    void ApplyStraightCommand(float forward)
    {
        leftWheel.motorTorque = forward * motorTorqueScale;
        rightWheel.motorTorque = forward * motorTorqueScale;

        NXT_BT_DriveController.Instance?.SendWheelPower(forward, forward);
    }

    void StopMotors()
    {
        leftWheel.motorTorque = 0f;
        rightWheel.motorTorque = 0f;

        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;

        NXT_BT_DriveController.Instance?.StopMotors();
    }

    // =================================================
    // VISUAL ROTATION PD
    // =================================================
    float YawFromDirection(Vector3 dir)
    {
        return Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
    }

    bool VisualRotateToLockedYaw_PD(float dt)
    {
        float currentYaw = rb.rotation.eulerAngles.y;
        float err = Mathf.DeltaAngle(currentYaw, visualTargetYawDeg);

        if (Mathf.Abs(err) <= visualYawToleranceDeg)
        {
            rb.MoveRotation(Quaternion.Euler(0f, visualTargetYawDeg, 0f));
            lastYawErr = 0f;
            return true;
        }

        float derr = (err - lastYawErr) / Mathf.Max(dt, 1e-4f);
        lastYawErr = err;

        float yawRate = yawKp * err + yawKd * derr;
        yawRate = Mathf.Clamp(yawRate, -maxYawRate, maxYawRate);

        rb.MoveRotation(Quaternion.Euler(0f, currentYaw + yawRate * dt, 0f));
        return false;
    }

    void ResetVisualYawLock()
    {
        visualYawLocked = false;
        lastYawErr = 0f;
    }

    // =================================================
    // JSON
    // =================================================
    void LoadJSON()
    {
        string path = Path.Combine(Application.streamingAssetsPath, jsonFileName);
        if (!File.Exists(path)) return;

        string json = File.ReadAllText(path);
        opData = JsonUtility.FromJson<AGVOperationRoot>("{\"robots\":" + json + "}");
    }

    public bool IsBusy() => state != MoveState.Idle;
}
