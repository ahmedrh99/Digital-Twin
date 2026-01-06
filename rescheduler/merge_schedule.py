
# ============================================================
# merge_schedule.py
# CORRECT: task-level precedence, no job serialization
# ============================================================

import json, re
from pathlib import Path
import pandas as pd


# ------------------------------------------------------------
# Helpers
# ------------------------------------------------------------

def parse_secs(x) -> float:
    if isinstance(x, (int, float)):
        return float(x)
    m = re.search(r"([\d.]+)", str(x))
    if not m:
        raise ValueError(f"Cannot parse duration: {x}")
    return float(m.group(1))


def load_json_list(path: str):
    obj = json.loads(Path(path).read_text(encoding="utf-8"))
    if isinstance(obj, dict) and "schedule" in obj:
        obj = obj["schedule"]
    if not isinstance(obj, list):
        raise ValueError("Expected JSON list.")
    return obj


def load_stamp(stamp_path=None, stamp_obj=None):
    if stamp_obj is not None:
        stamp = stamp_obj
    else:
        stamp = json.loads(Path(stamp_path).read_text(encoding="utf-8"))

    ts = float(stamp["timestamp"])

    jt_to_robot = {}
    busy_keys = set()

    for j in stamp.get("jobs", []):
        jid = int(j["job"])
        for t in j.get("tasks", []):
            tid = int(t["task"])
            rid = str(t["Robot_id"])
            jt_to_robot[(jid, tid)] = rid

            if str(t.get("state", "")).upper() == "ONGOING":
                busy_keys.add((jid, tid))

    return ts, jt_to_robot, busy_keys


def build_prefix_and_busy(original_schedule_path, ts, busy_keys):
    orig = load_json_list(original_schedule_path)

    by_jt = {(int(o["job"]), int(o["task"])): o for o in orig}

    busy_ops = []
    for jt in sorted(busy_keys):
        if jt not in by_jt:
            raise ValueError(f"BUSY task {jt} not found in original schedule")
        busy_ops.append(by_jt[jt])

    prefix = []
    for o in orig:
        jt = (int(o["job"]), int(o["task"]))
        if float(o["start_time"]) < ts and jt not in busy_keys:
            prefix.append(o)

    return prefix, busy_ops


def init_robot_availability(ts, busy_ops):
    robot_available = {}
    for o in busy_ops:
        rid = o["Robot_id"]
        et = float(o["end_time"])
        robot_available[rid] = max(robot_available.get(rid, ts), et)
    return robot_available


def build_operation_lookup(unscheduled_jobs_path):
    uns = json.loads(Path(unscheduled_jobs_path).read_text(encoding="utf-8"))
    lookup = {}

    for j in uns:
        jid = int(j["job"])
        for t in j["tasks"]:
            tid = int(t["task"])
            lookup[(jid, tid)] = {
                "name": t["operation"]["name"],
                "duration": t["operation"]["duration"],
            }
    return lookup


# ------------------------------------------------------------
# MAIN MERGE FUNCTION (CORRECT)
# ------------------------------------------------------------

def merge_schedule(
    original_schedule,
    stamp_path=None,
    stamp_obj=None,
    rescheduled_csv=None,
    job_map_path=None,
    task_map_path=None,
    unscheduled_jobs=None,
    out_path="merged_schedule.json"
):
    # --------------------------------------------------------
    # Load snapshot
    # --------------------------------------------------------
    ts, jt_to_robot, busy_keys = load_stamp(stamp_path, stamp_obj)

    # --------------------------------------------------------
    # Prefix + busy ops (from original schedule)
    # --------------------------------------------------------
    prefix, busy_ops = build_prefix_and_busy(original_schedule, ts, busy_keys)

    # --------------------------------------------------------
    # Availability tracking
    # --------------------------------------------------------
    robot_available = init_robot_availability(ts, busy_ops)

    # 🔑 Track task-level precedence
    last_task_end = {}

    for o in prefix + busy_ops:
        jid = int(o["job"])
        tid = int(o["task"])
        last_task_end[(jid, tid)] = float(o["end_time"])

    scheduled_jt = set(last_task_end.keys())

    # --------------------------------------------------------
    # Maps
    # --------------------------------------------------------
    job_map = json.loads(Path(job_map_path).read_text(encoding="utf-8"))
    task_map = json.loads(Path(task_map_path).read_text(encoding="utf-8"))
    op_lookup = build_operation_lookup(unscheduled_jobs)

    # --------------------------------------------------------
    # Rescheduled ops
    # --------------------------------------------------------
    res = pd.read_csv(rescheduled_csv)
    tail = []

    for _, r in res.iterrows():
        new_job_id = int(r.job_id)
        op_id = int(r.op_id)
        dur = float(r.op_time)

        orig_job = int(job_map[new_job_id])
        orig_task = int(task_map[str(new_job_id)][op_id])

        # ❌ skip duplicates
        if (orig_job, orig_task) in scheduled_jt:
            continue

        rid = jt_to_robot[(orig_job, orig_task)]
        op = op_lookup[(orig_job, orig_task)]

        # ✅ TRUE precedence enforcement
        prev_end = ts
        if orig_task > 0:
            prev_end = last_task_end.get((orig_job, orig_task - 1), ts)

        st = max(
            ts,
            robot_available.get(rid, ts),
            prev_end
        )
        et = st + dur

        robot_available[rid] = et
        last_task_end[(orig_job, orig_task)] = et
        scheduled_jt.add((orig_job, orig_task))

        tail.append({
            "job": orig_job,
            "task": orig_task,
            "Robot_id": rid,
            "start_time": st,
            "end_time": et,
            "operation": {
                "name": op["name"],
                "duration": f"{dur:.2f}s"
            }
        })

    merged = prefix + busy_ops + tail
    Path(out_path).write_text(json.dumps(merged, indent=2), encoding="utf-8")

    print("✔ Merge completed correctly")
    print(f"  Prefix: {len(prefix)}")
    print(f"  Busy:   {len(busy_ops)}")
    print(f"  Tail:   {len(tail)}")
    print(f"  Total:  {len(merged)}")

    return merged
