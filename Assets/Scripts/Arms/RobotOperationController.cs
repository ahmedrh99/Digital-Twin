using UnityEngine;
using System;
using System.IO;

[System.Serializable]
public class Operation
{
    public string name;
    public string duration;
    public float[] position; // [x, y, z]
}

[System.Serializable]
public class RobotOperations
{
    public string robotId;
    public Operation[] operations;
}

[System.Serializable]
public class RobotOperationRoot
{
    public RobotOperations[] robots;
}


public class RobotOperationController : MonoBehaviour
{
    [Header("References")]
    public JpointCommands robot;
    public MqttBridge mqtt;
    public GripperSuction gripper;

    [Header("Motion Settings")]
    public float publishHz = 50f;
    public float angleToleranceDeg = 1.0f; // tolerance for movement finish

    [Header("JSON File Name")]
    public string jsonFileName = "Right_Arm_Operations.json";

    [Header("Manual Control")]
    public bool allowKeyboardControl = false;

    private bool hasPublishedThisStep = false;

    public float sentspeed = 2000f;

    private float lastStepTime = 0f;  // track last step execution
    public float stepDelay = 0.5f;    // 0.5 seconds delay







    [Serializable]
    public class Step
    {
        public float[] joints;
        public int pump;
    }

    [Serializable]
    public class Operation
    {
        public string name;
        public Step[] steps;
    }

    [Serializable]
    public class OperationFile
    {
        public string robotId;
        public Operation[] operations;
    }

    private OperationFile opData;
    private Operation currentOp;
    private int currentStep = 0;
    //private float[] streamedJoints = new float[6];

    private bool executing = false;
    private float nextPublish;
    private float operationStartTime;
    private int currentPumpState = 0;


    void Start()
    {
        LoadJSON();
    }

    void LoadJSON()
    {
        string path = Path.Combine(Application.streamingAssetsPath, jsonFileName);

        if (!File.Exists(path))
        {
            Debug.LogError(" Operations JSON not found: " + path);
            return;
        }

        string json = File.ReadAllText(path);
        opData = JsonUtility.FromJson<OperationFile>(json);

        Debug.Log($" Loaded operations for robot: {opData.robotId}");
        Debug.Log($" Number of operations: {opData.operations.Length}");

        foreach (var op in opData.operations)
            Debug.Log($" ➜ Operation: {op.name} | Steps: {op.steps.Length}");
    }

    void Update()
    {

        if (mqtt.CurrentMode != 2)
            return;


        if (allowKeyboardControl)
        {
            if (!executing)
                CheckKeyInputs();
            else
                RunCurrentStep();
        }
        else //if (executing)
        {
            RunCurrentStep();
        }
    }
    /*void Update()
    {
        if (allowKeyboardControl)
        {
            // Always check for key inputs
            CheckKeyInputs();
        }

        // Always run the step loop (active or idle)
        RunCurrentStep();
    }*/


    void CheckKeyInputs()
    {
        if (opData == null) return;

        for (int i = 0; i < opData.operations.Length; i++)
        {
            if (Input.GetKeyDown((i + 1).ToString()))
                StartOperation(i);
        }
    }

    public void StartOperation(int index)
    {
        currentOp = opData.operations[index];
        currentStep = 0;
        //for (int i = 0; i < 6; i++)
        //    streamedJoints[i] = currentOp.steps[0].joints[i];

        executing = true;
        operationStartTime = Time.time;

        Debug.Log($" Starting: {currentOp.name}");
    }


    /*void RunCurrentStep()
    {
        Step step;

        if (executing && currentStep < currentOp.steps.Length)
        {
            // Normal operation step
            step = currentOp.steps[currentStep];
            robot.SetJointAnglesDeg(step.joints, 0.5f);
            if (gripper != null)
            {
                gripper.SetPump(step.pump);
                currentPumpState = step.pump;
            }
            PublishStep(step);

            if (TargetReached())
                currentStep++;
        }
        else
        {
            // Idle keep-alive
            step = new Step
            {
                joints = robot.GetCurrentAnglesDegCopy(),
                pump = currentPumpState
            };
            PublishStep(step);
        }
    } used to be this */


    /*
    void RunCurrentStep()
    {
        if (currentStep >= currentOp.steps.Length)
        {
            FinishOperation();
            return;
        }

        Step step = currentOp.steps[currentStep];

        // Command robot movement
        robot.SetJointAnglesDeg(step.joints, 0.5f);

        // Pump on/off
        if (gripper != null)
            gripper.SetPump(step.pump);

        PublishStep(step);

        if (TargetReached())
        {
            //Debug.Log($"✔ Step {currentStep + 1}/{currentOp.steps.Length} reached");
            currentStep++;
        }
    }*/

    void RunCurrentStep()
    {
        if (currentOp == null || currentStep >= currentOp.steps.Length)
        {
            FinishOperation();
            return;
        }

        // Wait for delay
        if (Time.time - lastStepTime < stepDelay)
            return;

        Step step = currentOp.steps[currentStep];

        // Command robot movement
        robot.SetJointAnglesDeg(step.joints, 0.5f);

        // Pump on/off
        if (gripper != null)
            gripper.SetPump(step.pump);

        // Publish the command
        PublishStep(step);

        lastStepTime = Time.time;  // reset timer

        // Move to next step if target reached (optional)
        if (TargetReached())
        {
            currentStep++;
        }
    }




    void PublishCurrentRobotState(int pumpState)
    {
        if (Time.time < nextPublish) return;
        nextPublish = Time.time + 1f / publishHz;

        float[] liveAngles = robot.GetCurrentAnglesDegCopy();  // <-- streamed live angles
        mqtt.PublishCommandExtended(liveAngles, pumpState, sentspeed);
    }


    bool TargetReached()
    {
        float[] current = robot.GetCurrentAnglesDegCopy();
        float[] target = robot.GetTargetAnglesDegCopy();

        if (current == null || target == null) return false;

        for (int i = 0; i < current.Length; i++)
        {
            if (Mathf.Abs(current[i] - target[i]) > angleToleranceDeg)
                return false;
        }
        return true;
    }

    void PublishStep(Step step)
    {
        if (Time.time < nextPublish) return;
        nextPublish = Time.time + 1f / publishHz;

        mqtt.PublishCommandExtended(step.joints, step.pump, sentspeed);
    }

    void FinishOperation()
    {
        executing = false;
        float duration = Time.time - operationStartTime;

        string id = (opData != null) ? opData.robotId : "Unknown";

        Debug.Log($" DONE — [{id}] {currentOp.name} | Duration: {duration:F2}s | Time: {DateTime.Now:HH:mm:ss}");
    }




    public void StartOperationByName(string name)
    {
        for (int i = 0; i < opData.operations.Length; i++)
        {
            if (opData.operations[i].name == name)
            {
                StartOperation(i);
                return;
            }
        }

        Debug.LogError($"Operation '{name}' not found!");
    }

    public bool IsRunningOperation()
    {
        return executing;
    }


}
