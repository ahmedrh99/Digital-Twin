using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using uPLibrary.Networking.M2Mqtt;
using uPLibrary.Networking.M2Mqtt.Messages;

public class TimeBasedScheduler : MonoBehaviour
{
    // =================================================
    // CONTROLLERS
    // =================================================
    [Header("Robot Controllers")]
    public RobotOperationController rightArm;
    public RobotOperationController leftArm;
    public NXT_Nav_RotateThenStraight agv;

    [Header("Conveyor Settings")]
    public float defaultConveyorTime = 6.2f;

    [Header("Initial Schedule JSON")]
    public TextAsset initialScheduleJson;

    [Header("Setup")]
    public float setupTime = 1.0f;

    // =================================================
    // MQTT
    // =================================================
    [Header("MQTT")]
    public string mqttBroker = "127.0.0.1";
    public int mqttPort = 1883;

    public string snapshotTopic = "factory/state/snapshot";
    public string scheduleUpdateTopic = "factory/schedule/update";

    private MqttClient mqttClient;

    // =================================================
    // JSON STRUCTURES
    // =================================================
    [System.Serializable]
    private class Wrapper { public List<ScheduledTask> items; }

    [System.Serializable]
    private class ScheduledTask
    {
        public int job;
        public int task;
        public string Robot_id;
        public float start_time;
        public float end_time;
        public Operation operation;

        [HideInInspector] public bool started;
        [HideInInspector] public bool finished;
    }

    [System.Serializable]
    private class Operation
    {
        public string name;
        public string duration;
    }

    // =================================================
    // SNAPSHOT STRUCTURES (MQTT OUTPUT)
    // =================================================
    [System.Serializable]
    private class Snapshot
    {
        public string event_type;
        public float timestamp;
        public List<JobSnapshot> jobs;
        public List<MachineSnapshot> machines;
    }

    [System.Serializable]
    private class JobSnapshot
    {
        public int job;
        public List<TaskSnapshot> tasks;
    }

    [System.Serializable]
    private class TaskSnapshot
    {
        public int task;
        public string Robot_id;
        public Operation operation;
        public string state;
        public float remaining_time;
    }

    [System.Serializable]
    private class MachineSnapshot
    {
        public int machine_id;
        public string robot;
        public string status;
    }

    // =================================================
    // TASK MAP (COMPOUND OPS — RESTORED)
    // =================================================
    private Dictionary<string, List<string>> taskMap =
        new Dictionary<string, List<string>>()
    {
        { "AGV Pick + Conveyor Drop", new List<string>{ "AGV Pick", "Conveyor Drop" } },
        { "Conveyor Pick + AGV Drop", new List<string>{ "Conveyor Pick", "AGV Drop" } },

        { "Conveyor Pick + Lane1 Drop", new List<string>{ "Conveyor Pick", "Lane1 Drop" } },
        { "Conveyor Pick + Lane2 Drop", new List<string>{ "Conveyor Pick", "Lane2 Drop" } },
        { "Conveyor Pick + Lane3 Drop", new List<string>{ "Conveyor Pick", "Lane3 Drop" } },
        { "Conveyor Pick + Lane4 Drop", new List<string>{ "Conveyor Pick", "Lane4 Drop" } },
        { "Conveyor Pick + Lane5 Drop", new List<string>{ "Conveyor Pick", "Lane5 Drop" } },

        { "Lane1 Pick + AGV Drop", new List<string>{ "Lane1 Pick", "AGV Drop" } },
        { "Lane2 Pick + AGV Drop", new List<string>{ "Lane2 Pick", "AGV Drop" } },
        { "Lane3 Pick + AGV Drop", new List<string>{ "Lane3 Pick", "AGV Drop" } },
        { "Lane4 Pick + AGV Drop", new List<string>{ "Lane4 Pick", "AGV Drop" } },
        { "Lane5 Pick + AGV Drop", new List<string>{ "Lane5 Pick", "AGV Drop" } },

        { "Lane1 Pick + Conveyor Drop", new List<string>{ "Lane1 Pick", "Conveyor Drop" } },
        { "Lane2 Pick + Conveyor Drop", new List<string>{ "Lane2 Pick", "Conveyor Drop" } },
        { "Lane3 Pick + Conveyor Drop", new List<string>{ "Lane3 Pick", "Conveyor Drop" } },
        { "Lane4 Pick + Conveyor Drop", new List<string>{ "Lane4 Pick", "Conveyor Drop" } },
        { "Lane5 Pick + Conveyor Drop", new List<string>{ "Lane5 Pick", "Conveyor Drop" } },

        { "right_to_left", new List<string>{ "WAIT_CONVEYOR" } },
        { "right_to_delivery + delivery_to_right", new List<string>{ "right_to_delivery", "delivery_to_right" } },
        { "rightt_to_leftt + left_to_delivery", new List<string>{ "rightt_to_leftt", "left_to_delivery" } }
    };

    // =================================================
    // INTERNAL
    // =================================================
    private float t0;
    private List<ScheduledTask> allTasks = new List<ScheduledTask>();
    private List<Coroutine> activeRoutines = new List<Coroutine>();

    // =================================================
    // UNITY
    // =================================================
    void Start()
    {
        InitMQTT();
        StartCoroutine(StartWithInitialSchedule());
    }

    void Update()
    {
        if (Input.GetKeyDown(KeyCode.S))
        {
            agv.SetDown(true);
            PublishSnapshot("AGV_DOWN");
        }

        if (Input.GetKeyDown(KeyCode.D))
        {
            agv.SetDown(false);
            PublishSnapshot("AGV_UP");
        }

        if (Input.GetKeyDown(KeyCode.A))
        {
           
            PublishSnapshot("AGV_ADDED");
        }
    }

    // =================================================
    // MQTT
    // =================================================
    void InitMQTT()
    {
        mqttClient = new MqttClient(
            mqttBroker,
            mqttPort,
            false,
            null,
            null,
            MqttSslProtocols.None
        );

        mqttClient.MqttMsgPublishReceived += OnMqttMessage;

        mqttClient.Connect(System.Guid.NewGuid().ToString());
        mqttClient.Subscribe(
            new[] { scheduleUpdateTopic },
            new[] { MqttMsgBase.QOS_LEVEL_AT_LEAST_ONCE }
        );

        Debug.Log("[MQTT] Connected & subscribed");
    }

    void OnMqttMessage(object sender, MqttMsgPublishEventArgs e)
    {
        if (e.Topic != scheduleUpdateTopic) return;

        string json = Encoding.UTF8.GetString(e.Message);
        Debug.Log("[MQTT] New schedule received");
        ApplyNewSchedule(json);
    }

    // =================================================
    // SCHEDULING
    // =================================================
    IEnumerator StartWithInitialSchedule()
    {
        yield return new WaitForSeconds(setupTime);
        ApplyNewSchedule(initialScheduleJson.text);
    }

    void ApplyNewSchedule(string json)
    {
        StopAllExecution();

        Wrapper data = JsonUtility.FromJson<Wrapper>("{\"items\":" + json + "}");
        allTasks = data.items;

        foreach (var t in allTasks)
        {
            t.started = false;
            t.finished = false;
        }

        t0 = Time.time;

        activeRoutines.Add(StartCoroutine(RunAGV(allTasks.Where(t => t.Robot_id == "AGV").ToList())));
        activeRoutines.Add(StartCoroutine(RunRightArm(allTasks.Where(t => t.Robot_id == "RightArm").ToList())));
        activeRoutines.Add(StartCoroutine(RunLeftArm(allTasks.Where(t => t.Robot_id == "LeftArm").ToList())));
        activeRoutines.Add(StartCoroutine(RunConveyor(allTasks.Where(t => t.Robot_id == "Conveyer").ToList())));
    }

    void StopAllExecution()
    {
        foreach (var c in activeRoutines)
            if (c != null) StopCoroutine(c);

        activeRoutines.Clear();
    }

    // =================================================
    // EXECUTION
    // =================================================
    IEnumerator RunAGV(List<ScheduledTask> tasks)
    {
        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            yield return WaitUntilTime(t.start_time);
            t.started = true;

            foreach (string op in ExpandOperation(t))
            {
                agv.StartOperationByName(op);
                while (agv.IsBusy()) yield return null;
            }

            t.finished = true;
        }
    }


    IEnumerator RunRightArm(List<ScheduledTask> tasks)
    {
        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            // Earliest start time (schedule)
            yield return WaitUntilTime(t.start_time);

            // NEW: precedence gate for AGV Pick tasks
            if (NeedsPrevTaskBecauseAgvPick(t))
            {
                Debug.Log($"[DEP] RightArm waiting: job={t.job} task={t.task} needs previous task finished (AGV Pick)");
                yield return WaitForPreviousTaskInJob(t);
            }

            t.started = true;

            foreach (string op in ExpandOperation(t))
            {
                rightArm.StartOperationByName(op);
                while (rightArm.IsRunningOperation()) yield return null;
            }

            t.finished = true;
        }
    }


    IEnumerator RunLeftArm(List<ScheduledTask> tasks)
    {
        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            yield return WaitUntilTime(t.start_time);

            if (NeedsPrevTaskBecauseAgvPick(t))
            {
                Debug.Log($"[DEP] LeftArm waiting: job={t.job} task={t.task} needs previous task finished (AGV Pick)");
                yield return WaitForPreviousTaskInJob(t);
            }

            t.started = true;

            foreach (string op in ExpandOperation(t))
            {
                leftArm.StartOperationByName(op);
                while (leftArm.IsRunningOperation()) yield return null;
            }

            t.finished = true;
        }
    }


    IEnumerator RunConveyor(List<ScheduledTask> tasks)
    {
        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            yield return WaitUntilTime(t.start_time);
            t.started = true;

            float d = Mathf.Max(defaultConveyorTime, t.end_time - t.start_time);
            yield return new WaitForSeconds(d);
            t.finished = true;
        }
    }

    // =================================================
    // SNAPSHOT
    // =================================================
    void PublishSnapshot(string eventType)
    {
        Snapshot snap = new Snapshot
        {
            event_type = eventType,
            timestamp = Time.time,
            jobs = new List<JobSnapshot>(),
            machines = new List<MachineSnapshot>()
        };

        foreach (var grp in allTasks.GroupBy(t => t.job))
        {
            JobSnapshot js = new JobSnapshot { job = grp.Key, tasks = new List<TaskSnapshot>() };

            foreach (var t in grp.Where(x => !x.finished))
            {
                js.tasks.Add(new TaskSnapshot
                {
                    task = t.task,
                    Robot_id = t.Robot_id,
                    operation = t.operation,
                    state = t.started ? "ONGOING" : "NOT_STARTED",
                    remaining_time = Mathf.Max(0, t.end_time - (Time.time - t0))
                });
            }

            if (js.tasks.Count > 0)
                snap.jobs.Add(js);
        }

        snap.machines.Add(new MachineSnapshot { machine_id = 1, robot = "AGV", status = agv.IsDown ? "DOWN" : (agv.IsBusy() ? "BUSY" : "IDLE") });
        snap.machines.Add(new MachineSnapshot { machine_id = 2, robot = "RightArm", status = rightArm.IsRunningOperation() ? "BUSY" : "IDLE" });
        snap.machines.Add(new MachineSnapshot { machine_id = 4, robot = "LeftArm", status = leftArm.IsRunningOperation() ? "BUSY" : "IDLE" });

        string json = JsonUtility.ToJson(snap, true);
        mqttClient.Publish(snapshotTopic, Encoding.UTF8.GetBytes(json));
        Debug.Log("[SNAPSHOT JSON]\n" + json);
    }

    IEnumerator WaitUntilTime(float t)
    {
        while (Time.time < t0 + t) yield return null;
    }

    IEnumerable<string> ExpandOperation(ScheduledTask task)
    {
        if (!taskMap.ContainsKey(task.operation.name))
            return new List<string> { task.operation.name };

        return taskMap[task.operation.name];
    }
    // Returns true if this ScheduledTask expands into an "AGV Pick" sub-operation
    bool NeedsPrevTaskBecauseAgvPick(ScheduledTask t)
    {
        if (t == null) return false;
        if (t.Robot_id == "AGV") return false; // only gate non-AGV machines

        // ExpandOperation already handles compound ops like "AGV Pick + Conveyor Drop"
        return ExpandOperation(t).Any(op => op == "AGV Pick");
    }

    // Wait until the previous task (by task index) in the SAME job is finished
    IEnumerator WaitForPreviousTaskInJob(ScheduledTask t)
    {
        // Find the highest task index < current task within same job
        var prev = allTasks
            .Where(x => x.job == t.job && x.task < t.task)
            .OrderByDescending(x => x.task)
            .FirstOrDefault();

        if (prev == null) yield break; // no predecessor

        // Wait until predecessor is finished
        while (!prev.finished)
            yield return null;
    }

}
