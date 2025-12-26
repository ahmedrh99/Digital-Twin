using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

public class ScheduledReader : MonoBehaviour
{
    // =================================================
    // REFERENCES
    // =================================================

    [Header("Controller")]
    public DualRobotSequenceController controller;

    [Header("Algorithm Output JSON")]
    public TextAsset algorithmJson;

    // =================================================
    // JSON DATA STRUCTURES
    // =================================================

    [System.Serializable]
    private class Wrapper
    {
        public List<ScheduledTask> items;
    }

    [System.Serializable]
    private class ScheduledTask
    {
        public int job;
        public int task;
        public string Robot_id;
        public float start_time;
        public float end_time;
        public Operation operation;
    }

    [System.Serializable]
    private class Operation
    {
        public string name;
        public string duration;
    }

    // =================================================
    // TASK MAP (HIGH → LOW LEVEL)
    // =================================================

    private Dictionary<string, List<string>> taskMap =
        new Dictionary<string, List<string>>()
    {
        {
            "AGV Pick + Conveyor Drop",
            new List<string> { "AGV Pick", "Conveyor Drop" }
        },
        {
            "Conveyor Pick + Lane1 Drop",
            new List<string> { "Conveyor Pick", "Lane1 Drop" }
        },
        {
            "Lane1 Pick + AGV Drop",
            new List<string> { "Lane1 Pick", "AGV Drop" }
        },
        {
            "right_to_left",
            new List<string> { "WAIT_CONVEYOR" }
        },
   
        {
            "storage_to_right",
            new List<string> { "storage_to_right" }
        },
        {
            "right_to_storage",
            new List<string> { "right_to_storage" }
        }
    };

    // =================================================
    // UNITY LIFECYCLE
    // =================================================

    void Start()
    {
        StartCoroutine(ProcessJobs());
    }

    // =================================================
    // CORE PIPELINE
    // =================================================

    private IEnumerator ProcessJobs()
    {
        if (algorithmJson == null)
        {
            Debug.LogError(" Algorithm JSON not assigned");
            yield break;
        }

        string wrappedJson = "{ \"items\": " + algorithmJson.text + " }";
        Wrapper data = JsonUtility.FromJson<Wrapper>(wrappedJson);

        if (data.items == null || data.items.Count == 0)
        {
            Debug.LogError(" No tasks found in JSON");
            yield break;
        }

        var jobs = data.items
            .GroupBy(t => t.job)
            .OrderBy(g => g.Key);

        foreach (var jobGroup in jobs)
        {
            Debug.Log($" Starting Job {jobGroup.Key}");

            var orderedTasks = jobGroup
                .OrderBy(t => t.start_time)
                .ToList();

            var sequence = BuildSequence(orderedTasks);

            controller.ExecuteSequence(sequence);

            while (controller.IsBusy())
                yield return null;

            Debug.Log($" Job {jobGroup.Key} completed");
        }

        Debug.Log(" All jobs executed successfully");
    }

    // =================================================
    // SEQUENCE BUILDER (ROBOT-AGNOSTIC)
    // =================================================

    private List<(string robotId, string operation)> BuildSequence(
        List<ScheduledTask> tasks)
    {
        var seq = new List<(string, string)>();

        foreach (var task in tasks)
        {
            // ✅ AGV: pass through directly
            //if (task.Robot_id == "AGV")
            //{
            //    seq.Add((task.Robot_id, task.operation.name));
            //    continue;
            //}

            // ✅ Non-AGV tasks must be in taskMap
            if (!taskMap.ContainsKey(task.operation.name))
            {
                Debug.LogError(
                    $" Unknown operation '{task.operation.name}' " +
                    $"for robot {task.Robot_id}"
                );
                continue;
            }

            foreach (string op in taskMap[task.operation.name])
            {
                seq.Add((task.Robot_id, op));
            }
        }

        return seq;
    }

}
