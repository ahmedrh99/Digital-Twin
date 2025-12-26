/*using UnityEngine;
using System.Collections;
using System.Collections.Generic;

public class DualRobotSequenceController : MonoBehaviour
{
    [Header("Robot Controllers")]
    public RobotOperationController rightArm;
    public RobotOperationController leftArm;

    [Header("Timing")]
    public float conveyorTransferTime = 5f; // Wait 6s for cube to arrive

    private bool sequenceRunning = false;

    // Define sequences here for test
    private Dictionary<int, List<(RobotOperationController, string)>> sequences;

    void Start()
    {
        // Easy to customize sequences
        sequences = new Dictionary<int, List<(RobotOperationController, string)>>()
        {
            { 0, new List<(RobotOperationController, string)>
                {
                    (rightArm, "Lane5 Pick"),
                    (rightArm, "Conveyor Drop"), 
                    (null, "WAIT_CONVEYOR"), 
                    (leftArm, "Conveyor pick"),
                    (leftArm, "Lane5 drop")
                }
            }
        };
    }

    void Update()
    {
        if (sequenceRunning) return;

        foreach (var key in sequences.Keys)
        {
            if (Input.GetKeyDown(key.ToString()))
            {
                StartCoroutine(RunSequence(key));
            }
        }
    }

    IEnumerator RunSequence(int seqKey)
    {
        sequenceRunning = true;
        Debug.Log($" Starting sequence {seqKey}");

        foreach (var step in sequences[seqKey])
        {
            RobotOperationController arm = step.Item1;
            string opName = step.Item2;

            // Detect wait event
            if (opName == "WAIT_CONVEYOR")
            {
                Debug.Log($" Waiting {conveyorTransferTime}s for cube to reach pickup...");
                yield return new WaitForSeconds(conveyorTransferTime);
                continue;
            }

            Debug.Log($" Executing: {arm.name} → {opName}");

            arm.StartOperationByName(opName);

            while (arm.IsRunningOperation())
                yield return null;
        }

        Debug.Log($" Sequence {seqKey} Completed");
        sequenceRunning = false;
    }
}*/

using UnityEngine;
using System.Collections;
using System.Collections.Generic;

public class DualRobotSequenceController : MonoBehaviour
{
    // =================================================
    // CONTROLLERS
    // =================================================

    [Header("Arm Controllers")]
    public RobotOperationController rightArm;
    public RobotOperationController leftArm;

    [Header("AGV Controller")]
    public NXT_Nav_RotateThenStraight agv;

    [Header("Conveyor Timing")]
    public float conveyorTransferTime = 6.2f; // seconds

    private bool sequenceRunning = false;

    // =================================================
    // PUBLIC API (ROBOT-AGNOSTIC)
    // =================================================

    public void ExecuteSequence(List<(string robotId, string operation)> seq)
    {
        if (sequenceRunning)
        {
            Debug.LogWarning("⚠ Controller busy, sequence ignored");
            return;
        }

        StartCoroutine(RunSequenceInternal(seq));
    }

    public bool IsBusy()
    {
        return sequenceRunning;
    }

    // =================================================
    // CORE EXECUTION LOGIC
    // =================================================

    private IEnumerator RunSequenceInternal(
        List<(string robotId, string operation)> seq)
    {
        sequenceRunning = true;
        Debug.Log("▶ Starting sequence execution");

        foreach (var step in seq)
        {
            string robotId = step.robotId;
            string opName = step.operation;

            // -------------------------------------------------
            // CONVEYOR (SIMULATED)
            // -------------------------------------------------
            if (opName == "WAIT_CONVEYOR")
            {
                Debug.Log($"⏳ Conveyor transfer → {conveyorTransferTime}s");
                yield return new WaitForSeconds(conveyorTransferTime);
                continue;
            }

            // -------------------------------------------------
            // AGV
            // -------------------------------------------------
            if (robotId == "AGV")
            {
                Debug.Log($"🚚 AGV → {opName}");
                agv.StartOperationByName(opName);

                while (agv.IsBusy())
                    yield return null;

                continue;
            }

            // -------------------------------------------------
            // RIGHT ARM
            // -------------------------------------------------
            if (robotId == "RightArm")
            {
                Debug.Log($"🤖 RightArm → {opName}");
                rightArm.StartOperationByName(opName);

                while (rightArm.IsRunningOperation())
                    yield return null;

                continue;
            }

            // -------------------------------------------------
            // LEFT ARM
            // -------------------------------------------------
            if (robotId == "LeftArm")
            {
                Debug.Log($"🤖 LeftArm → {opName}");
                leftArm.StartOperationByName(opName);

                while (leftArm.IsRunningOperation())
                    yield return null;

                continue;
            }

            // -------------------------------------------------
            // UNKNOWN ROBOT
            // -------------------------------------------------
            Debug.LogError(
                $"❌ Unknown robotId '{robotId}' for operation '{opName}'"
            );
        }

        Debug.Log("✔ Sequence execution completed");
        sequenceRunning = false;
    }
}

