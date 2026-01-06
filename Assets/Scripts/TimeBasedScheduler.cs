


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
    public int mqttPort = 1884;

    public string snapshotTopic = "state/snapshot";
    public string scheduleUpdateTopic = "schedule/update";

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
    // SNAPSHOT STRUCTURES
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
    // TASK MAP
    // =================================================
    private Dictionary<string, List<string>> taskMap =
        new Dictionary<string, List<string>>()
    {
        { "AGV Pick + Conveyor Drop", new(){ "AGV Pick", "Conveyor Drop" } },
        { "Conveyor Pick + AGV Drop", new(){ "Conveyor Pick", "AGV Drop" } },

        { "Conveyor Pick + Lane1 Drop", new(){ "Conveyor Pick", "Lane1 Drop" } },
        { "Conveyor Pick + Lane2 Drop", new(){ "Conveyor Pick", "Lane2 Drop" } },
        { "Conveyor Pick + Lane3 Drop", new(){ "Conveyor Pick", "Lane3 Drop" } },
        { "Conveyor Pick + Lane4 Drop", new(){ "Conveyor Pick", "Lane4 Drop" } },
        { "Conveyor Pick + Lane5 Drop", new(){ "Conveyor Pick", "Lane5 Drop" } },

        { "Lane1 Pick + AGV Drop", new(){ "Lane1 Pick", "AGV Drop" } },
        { "Lane2 Pick + AGV Drop", new(){ "Lane2 Pick", "AGV Drop" } },
        { "Lane3 Pick + AGV Drop", new(){ "Lane3 Pick", "AGV Drop" } },
        { "Lane4 Pick + AGV Drop", new(){ "Lane4 Pick", "AGV Drop" } },
        { "Lane5 Pick + AGV Drop", new(){ "Lane5 Pick", "AGV Drop" } },

        { "Lane1 Pick + Conveyor Drop", new(){ "Lane1 Pick", "Conveyor Drop" } },
        { "Lane2 Pick + Conveyor Drop", new(){ "Lane2 Pick", "Conveyor Drop" } },
        { "Lane3 Pick + Conveyor Drop", new(){ "Lane3 Pick", "Conveyor Drop" } },
        { "Lane4 Pick + Conveyor Drop", new(){ "Lane4 Pick", "Conveyor Drop" } },
        { "Lane5 Pick + Conveyor Drop", new(){ "Lane5 Pick", "Conveyor Drop" } },

        { "right_to_left", new(){ "WAIT_CONVEYOR" } },
        { "right_to_delivery + delivery_to_right", new(){ "right_to_delivery", "delivery_to_right" } },
        { "rightt_to_leftt + left_to_delivery", new(){ "rightt_to_leftt", "left_to_delivery" } },
        { "delivery_to_right + right_to_delivery", new(){ "delivery_to_right", "right_to_delivery" } }
    };

    // =================================================
    // INTERNAL STATE
    // =================================================
    private float t0;
    private List<ScheduledTask> allTasks = new();
    private List<Coroutine> activeRoutines = new();

    private string pendingScheduleJson = null;
    private bool hasNewSchedule = false;

    // ✅ One press "arms" rescheduling; schedule can arrive later
    private bool rescheduleRequested = false;

    private int scheduleGeneration = 0;   // 🔒 invalidate old loops when we actually switch

    private readonly object scheduleLock = new object();
    private bool initialScheduleApplied = false;
    private bool isInitialSchedule = true;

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
            rescheduleRequested = true;      // ✅ one press is enough
            PublishSnapshot("AGV_DOWN");
            Debug.Log("[MAIN] AGV_DOWN pressed -> waiting for new schedule; current tasks continue.");
        }

        if (Input.GetKeyDown(KeyCode.D))
        {
            agv.SetDown(false);
            rescheduleRequested = true;      // ✅ one press is enough
            PublishSnapshot("AGV_UP");
            Debug.Log("[MAIN] AGV_UP pressed -> waiting for new schedule; current tasks continue.");
        }
    }

    // =================================================
    // MQTT
    // =================================================
    void InitMQTT()
    {
        mqttClient = new MqttClient(mqttBroker, mqttPort, false, null, null, MqttSslProtocols.None);
        mqttClient.MqttMsgPublishReceived += OnMqttMessage;
        mqttClient.Connect(System.Guid.NewGuid().ToString());
        mqttClient.Subscribe(new[] { scheduleUpdateTopic }, new[] { MqttMsgBase.QOS_LEVEL_AT_LEAST_ONCE });
        Debug.Log("[MQTT] Connected & subscribed");
    }

    void OnMqttMessage(object sender, MqttMsgPublishEventArgs e)
    {
        if (e.Topic != scheduleUpdateTopic || !initialScheduleApplied) return;

        string json = Encoding.UTF8.GetString(e.Message);
        Debug.Log("[MQTT] Schedule RECEIVED:\n" + json);

        lock (scheduleLock)
        {
            pendingScheduleJson = json;
            hasNewSchedule = true;
        }

        if (rescheduleRequested)
            Debug.Log("[MQTT] Reschedule is armed; new schedule will apply after the NEXT task finishes.");
    }

    // =================================================
    // SCHEDULING
    // =================================================
    IEnumerator StartWithInitialSchedule()
    {
        yield return new WaitForSeconds(setupTime);
        ApplyNewSchedule(initialScheduleJson.text);
        initialScheduleApplied = true;
        Debug.Log("[SCHEDULER] Initial schedule applied");
    }

    void ApplyNewSchedule(string json)
    {
        StopAllExecution();

        Wrapper data = JsonUtility.FromJson<Wrapper>("{\"items\":" + json + "}");
        if (data == null || data.items == null) data = new Wrapper { items = new List<ScheduledTask>() };

        if (isInitialSchedule)
        {
            allTasks = data.items;
            isInitialSchedule = false;
        }
        else
        {
            // ✅ NO "safe start" shifting.
            // We ONLY normalize so the FIRST task of the new schedule starts at t=0 from the switch moment.
            float earliest = (data.items.Count > 0) ? data.items.Min(t => t.start_time) : 0f;

            allTasks = data.items
                .Select(t =>
                {
                    t.start_time -= earliest;   // first task becomes start_time = 0
                    t.end_time -= earliest;
                    t.started = false;
                    t.finished = false;
                    return t;
                })
                .ToList();

            Debug.Log($"[SCHEDULER] New schedule normalized (earliest start was {earliest:F2}s -> now starts at 0.00s).");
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
    // EXECUTION (GENERATION-SAFE)
    // =================================================
    IEnumerator RunAGV(List<ScheduledTask> tasks)
    {
        int myGen = scheduleGeneration;

        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            if (myGen != scheduleGeneration) yield break;

            yield return WaitUntilTime(t.start_time);
            if (myGen != scheduleGeneration) yield break;

            t.started = true;

            foreach (var op in ExpandOperation(t))
            {
                agv.StartOperationByName(op);
                while (agv.IsBusy()) yield return null;
            }

            t.finished = true;

            // ✅ switch as soon as *this* task finishes (first finisher triggers the switch)
            yield return TrySwitchSchedule();
            if (myGen != scheduleGeneration) yield break;
        }
    }

    IEnumerator RunRightArm(List<ScheduledTask> tasks)
    {
        int myGen = scheduleGeneration;

        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            if (myGen != scheduleGeneration) yield break;

            yield return WaitUntilTime(t.start_time);
            if (myGen != scheduleGeneration) yield break;

            if (NeedsPrevTaskBecauseAgvPick(t))
                yield return WaitForPreviousTaskInJob(t);

            if (myGen != scheduleGeneration) yield break;

            t.started = true;

            foreach (var op in ExpandOperation(t))
            {
                rightArm.StartOperationByName(op);
                while (rightArm.IsRunningOperation()) yield return null;
            }

            t.finished = true;

            // ✅ switch as soon as *this* task finishes
            yield return TrySwitchSchedule();
            if (myGen != scheduleGeneration) yield break;
        }
    }

    IEnumerator RunLeftArm(List<ScheduledTask> tasks)
    {
        int myGen = scheduleGeneration;

        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            if (myGen != scheduleGeneration) yield break;

            yield return WaitUntilTime(t.start_time);
            if (myGen != scheduleGeneration) yield break;

            if (NeedsPrevTaskBecauseAgvPick(t))
                yield return WaitForPreviousTaskInJob(t);

            if (myGen != scheduleGeneration) yield break;

            t.started = true;

            foreach (var op in ExpandOperation(t))
            {
                leftArm.StartOperationByName(op);
                while (leftArm.IsRunningOperation()) yield return null;
            }

            t.finished = true;

            // ✅ switch as soon as *this* task finishes
            yield return TrySwitchSchedule();
            if (myGen != scheduleGeneration) yield break;
        }
    }

    IEnumerator RunConveyor(List<ScheduledTask> tasks)
    {
        int myGen = scheduleGeneration;

        foreach (var t in tasks.OrderBy(x => x.start_time))
        {
            if (myGen != scheduleGeneration) yield break;

            yield return WaitUntilTime(t.start_time);
            if (myGen != scheduleGeneration) yield break;

            t.started = true;

            yield return new WaitForSeconds(Mathf.Max(defaultConveyorTime, t.end_time - t.start_time));
            t.finished = true;

            // ✅ switch as soon as *this* task finishes
            yield return TrySwitchSchedule();
            if (myGen != scheduleGeneration) yield break;
        }
    }

    IEnumerator TrySwitchSchedule()
    {
        // Apply when:
        // 1) user pressed S or D (rescheduleRequested),
        // 2) a new schedule has arrived,
        // 3) AND the first currently-running task just finished (this is exactly when this function is called)
        if (rescheduleRequested && hasNewSchedule)
        {
            string json;
            lock (scheduleLock)
            {
                json = pendingScheduleJson;
                pendingScheduleJson = null;
                hasNewSchedule = false;
            }

            rescheduleRequested = false;

            Debug.Log("[SCHEDULER] Switching to new schedule (triggered by first finished task)");
            scheduleGeneration++; // invalidate all old loops immediately
            ApplyNewSchedule(json);
            yield break;
        }

        yield break;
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
                bool agvDown = (agv != null && agv.IsDown);

                string st;
                float rem;

                if (agvDown && t.Robot_id == "AGV" && t.started && !t.finished)
                {
                    st = "NOT_STARTED";
                    rem = 0f;
                }
                else
                {
                    st = t.started ? "ONGOING" : "NOT_STARTED";
                    rem = Mathf.Max(0, t.end_time - (Time.time - t0));
                }

                js.tasks.Add(new TaskSnapshot
                {
                    task = t.task,
                    Robot_id = t.Robot_id,
                    operation = t.operation,
                    state = st,
                    remaining_time = rem
                });
            }

            if (js.tasks.Count > 0)
                snap.jobs.Add(js);
        }

        snap.machines.Add(new MachineSnapshot { machine_id = 1, robot = "AGV", status = agv.IsDown ? "DOWN" : (agv.IsBusy() ? "BUSY" : "IDLE") });
        snap.machines.Add(new MachineSnapshot { machine_id = 2, robot = "RightArm", status = rightArm.IsRunningOperation() ? "BUSY" : "IDLE" });
        snap.machines.Add(new MachineSnapshot { machine_id = 4, robot = "LeftArm", status = leftArm.IsRunningOperation() ? "BUSY" : "IDLE" });

        mqttClient.Publish(snapshotTopic, Encoding.UTF8.GetBytes(JsonUtility.ToJson(snap, true)));
        //Debug.Log("[MQTT] SNAPSHOT:\n" + snap);
        string payload = JsonUtility.ToJson(snap, true);

        Debug.Log("[SNAPSHOT OUT]\n" + payload);

    }

    // =================================================
    // HELPERS
    // =================================================
    IEnumerator WaitUntilTime(float t)
    {
        while (Time.time < t0 + t) yield return null;
    }

    IEnumerable<string> ExpandOperation(ScheduledTask task)
    {
        return taskMap.ContainsKey(task.operation.name)
            ? taskMap[task.operation.name]
            : new List<string> { task.operation.name };
    }

    bool NeedsPrevTaskBecauseAgvPick(ScheduledTask t)
    {
        if (t.Robot_id == "AGV") return false;
        return ExpandOperation(t).Any(op => op == "AGV Pick");
    }

    IEnumerator WaitForPreviousTaskInJob(ScheduledTask t)
    {
        var prev = allTasks
            .Where(x => x.job == t.job && x.task < t.task)
            .OrderByDescending(x => x.task)
            .FirstOrDefault();

        if (prev == null) yield break;
        while (!prev.finished) yield return null;
    }
}
