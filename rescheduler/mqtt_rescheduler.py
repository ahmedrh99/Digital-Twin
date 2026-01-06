# ============================================================
# mqtt_rescheduler.py
# EVENT-DRIVEN AGV COUNTER + RESCHEDULE + MERGE + MQTT
# ===========================================================
'''
import json, re, csv
from pathlib import Path
import torch
import paho.mqtt.client as mqtt
import pandas as pd

# ============================================================
# CONFIG
# ============================================================

MQTT_BROKER = "127.0.0.1"
MQTT_PORT = 1884

SNAPSHOT_TOPIC = "state/snapshot"
SCHEDULE_TOPIC = "schedule/update"

UNSCHEDULED_JOBS = "unscheduled_jobs_2.json"
ORIGINAL_SCHEDULE = "scheduled_job_flat_sorted.json"
PPO_CKPT = "saved_models/ppo_DANMO_10x5.pt"

OUT_DIR = Path("reschedule_outputs")
OUT_DIR.mkdir(exist_ok=True)

STATE_FILE = Path("agv_state.json")

device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

# ============================================================
# HELPERS
# ============================================================

def parse_secs(x):
    if isinstance(x, (int, float)):
        return float(x)
    return float(re.search(r"([\d.]+)", str(x)).group(1))


def load_agv_count():
    if not STATE_FILE.exists():
        STATE_FILE.write_text(json.dumps({"agv_count": 1}))
    return json.loads(STATE_FILE.read_text())["agv_count"]


def save_agv_count(c):
    STATE_FILE.write_text(json.dumps({"agv_count": c}))


def update_agv_count(event):
    c = load_agv_count()
    if event == "AGV_DOWN":
        c = max(0, c - 1)
    elif event == "AGV_UP":
        c += 1
    save_agv_count(c)
    return c


# ============================================================
# STEP 1 — EXTRACT RUNNABLE TASKS (CORE LOGIC)
# ============================================================




def extract_runnable_tasks(stamp, unscheduled_jobs, agv_count):

    duration = {
        (j["job"], t["task"]): parse_secs(t["operation"]["duration"])
        for j in unscheduled_jobs
        for t in j["tasks"]
    }

    runnable = {}

    for job in stamp["jobs"]:
        jid = job["job"]

        pending = sorted(
            [t for t in job["tasks"] if t["state"].upper() == "NOT_STARTED"],
            key=lambda x: x["task"]
        )

        if not pending:
            continue

        ops = []
        for t in pending:
            # 🚫 AGV blocks everything from here onward
            if t["Robot_id"] == "AGV" and agv_count == 0:
                break

            ops.append((t["task"], t["Robot_id"], duration[(jid, t["task"])]))

        if ops:
            runnable[jid] = ops

    return runnable


# ============================================================
# STEP 2 — BUILD FJS INSTANCE
# ============================================================

def build_fjs(runnable, agv_count):
    robot_map = {
        "RightArm": [2],
        "Conveyer": [3],
        "LeftArm": [4]
    }

    if agv_count > 0:
        robot_map["AGV"] = list(range(1, agv_count + 1))

    jobs = sorted(runnable)
    task_map = {}

    lines = [f"{len(jobs)}\t{max(4, agv_count)}\t1"]

    for i, jid in enumerate(jobs):
        ops = runnable[jid]
        task_map[str(i)] = [t for t, _, _ in ops]

        row = [str(len(ops))]
        for tid, rid, dur in ops:
            machines = robot_map[rid]
            row.append(str(len(machines)))
            for m in machines:
                row.extend([str(m), f"{dur:.2f}", f"{dur:.2f}", "0"])
        lines.append("\t".join(row))

    (OUT_DIR / "instance.fjs").write_text("\n".join(lines))
    (OUT_DIR / "job_map.json").write_text(json.dumps(jobs, indent=2))
    (OUT_DIR / "task_map.json").write_text(json.dumps(task_map, indent=2))


# ============================================================
# STEP 3 — DUMMY RESCHEDULER (SAFE, ALWAYS PRODUCES CSV)
# ============================================================

    
def reschedule_to_csv():
    """
    Minimal deterministic scheduler:
    • Picks first machine candidate
    • Writes rescheduled_actions.csv
    IMPORTANT: op_id must be PER-JOB (0..n_ops-1), not global.
    """

    inst_lines = (OUT_DIR / "instance.fjs").read_text().splitlines()
    n_jobs, n_machines, _ = map(int, inst_lines[0].split())

    rows = []

    for j in range(n_jobs):
        tokens = inst_lines[j + 1].split()
        p = 0
        n_ops = int(tokens[p]); p += 1

        for local_op_id in range(n_ops):
            k = int(tokens[p]); p += 1

            # choose first candidate machine in FJS line
            m = int(tokens[p]) - 1
            dur = float(tokens[p + 1])

            # skip remaining candidate blocks for this op
            p += 4 * k

            rows.append([j, local_op_id, m, dur])

    with open(OUT_DIR / "rescheduled_actions.csv", "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["job_id", "op_id", "mach_id", "op_time"])
        w.writerows(rows)

    print(f"✅ rescheduled_actions.csv written ({len(rows)} ops)")



# ============================================================
# STEP 4 — MERGE (YOUR EXISTING LOGIC)
# ============================================================

from merge_schedule import merge_schedule


# ============================================================
# MQTT CALLBACK
# ============================================================

def on_snapshot(client, userdata, msg):
    stamp = json.loads(msg.payload.decode())
    event = stamp.get("event_type", "").upper()
    agv = update_agv_count(event)

    print(f"\n🚜 EVENT={event} | AGVs={agv}")

    uns = json.loads(Path(UNSCHEDULED_JOBS).read_text())
    runnable = extract_runnable_tasks(stamp, uns, agv)

    if not runnable:
        print("⚠ No runnable tasks — publishing prefix+busy only")

    build_fjs(runnable, agv)
    reschedule_to_csv()

    merged = merge_schedule(
        original_schedule=ORIGINAL_SCHEDULE,
        stamp_obj=stamp,
        rescheduled_csv=OUT_DIR / "rescheduled_actions.csv",
        job_map_path=OUT_DIR / "job_map.json",
        task_map_path=OUT_DIR / "task_map.json",
        unscheduled_jobs=UNSCHEDULED_JOBS,
        out_path="merged_schedule.json"
    )
    print("📤 Publishing to topic:", SCHEDULE_TOPIC)
    #print("📦 Payload:")
    #print(merged)


    client.publish(SCHEDULE_TOPIC, json.dumps(merged, indent=2))
    print("📤 Published MERGED schedule to Unity")


# ============================================================
# MAIN
# ============================================================

client = mqtt.Client()
client.on_message = on_snapshot
client.connect(MQTT_BROKER, MQTT_PORT)
client.subscribe(SNAPSHOT_TOPIC)

print("🟢 MQTT Rescheduler running")
client.loop_forever()
'''
# ============================================================
# mqtt_rescheduler.py
# EVENT-DRIVEN AGV COUNTER + RESCHEDULE + MERGE + MQTT + PLOTTING
# ============================================================
# mqtt_rescheduler_with_gantt.py
# EVENT-DRIVEN AGV COUNTER + RESCHEDULE + MERGE + MQTT + GANTT
# ============================================================
'''
import json, re, csv
from pathlib import Path
import torch
import paho.mqtt.client as mqtt
import pandas as pd
import matplotlib.pyplot as plt

# ============================================================
# CONFIG
# ============================================================

MQTT_BROKER = "127.0.0.1"
MQTT_PORT = 1884

SNAPSHOT_TOPIC = "state/snapshot"
SCHEDULE_TOPIC = "schedule/update"

UNSCHEDULED_JOBS = "unscheduled_jobs_2.json"
ORIGINAL_SCHEDULE = "scheduled_job_flat_sorted.json"

OUT_DIR = Path("reschedule_outputs")
OUT_DIR.mkdir(exist_ok=True)

STATE_FILE = Path("agv_state.json")

device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

# ============================================================
# HELPERS
# ============================================================

def parse_secs(x):
    if isinstance(x, (int, float)):
        return float(x)
    return float(re.search(r"([\d.]+)", str(x)).group(1))

def load_agv_count():
    if not STATE_FILE.exists():
        STATE_FILE.write_text(json.dumps({"agv_count": 1}))
    return json.loads(STATE_FILE.read_text())["agv_count"]

def save_agv_count(c):
    STATE_FILE.write_text(json.dumps({"agv_count": c}))

def update_agv_count(event):
    c = load_agv_count()
    if event == "AGV_DOWN":
        c = max(0, c - 1)
    elif event == "AGV_UP":
        c += 1
    save_agv_count(c)
    return c

# ============================================================
# STEP 1 — EXTRACT RUNNABLE TASKS
# ============================================================

def extract_runnable_tasks(stamp, unscheduled_jobs, agv_count):
    duration = {
        (j["job"], t["task"]): parse_secs(t["operation"]["duration"])
        for j in unscheduled_jobs
        for t in j["tasks"]
    }

    runnable = {}

    for job in stamp["jobs"]:
        jid = job["job"]

        pending = sorted(
            [t for t in job["tasks"] if t["state"].upper() == "NOT_STARTED"],
            key=lambda x: x["task"]
        )

        if not pending:
            continue

        ops = []
        for t in pending:
            if t["Robot_id"] == "AGV" and agv_count == 0:
                break
            ops.append((t["task"], t["Robot_id"], duration[(jid, t["task"])]))

        if ops:
            runnable[jid] = ops

    return runnable

# ============================================================
# STEP 2 — BUILD FJS INSTANCE
# ============================================================

def build_fjs(runnable, agv_count):
    robot_map = {
        "RightArm": [2],
        "Conveyer": [3],
        "LeftArm": [4]
    }

    if agv_count > 0:
        robot_map["AGV"] = list(range(1, agv_count + 1))

    jobs = sorted(runnable)
    task_map = {}

    lines = [f"{len(jobs)}\t{max(4, agv_count)}\t1"]

    for i, jid in enumerate(jobs):
        ops = runnable[jid]
        task_map[str(i)] = [t for t, _, _ in ops]

        row = [str(len(ops))]
        for tid, rid, dur in ops:
            machines = robot_map[rid]
            row.append(str(len(machines)))
            for m in machines:
                row.extend([str(m), f"{dur:.2f}", f"{dur:.2f}", "0"])
        lines.append("\t".join(row))

    (OUT_DIR / "instance.fjs").write_text("\n".join(lines))
    (OUT_DIR / "job_map.json").write_text(json.dumps(jobs, indent=2))
    (OUT_DIR / "task_map.json").write_text(json.dumps(task_map, indent=2))

# ============================================================
# STEP 3 — RESCHEDULER (CSV)
# ============================================================

def reschedule_to_csv():
    inst_lines = (OUT_DIR / "instance.fjs").read_text().splitlines()
    n_jobs, _, _ = map(int, inst_lines[0].split())

    rows = []

    for j in range(n_jobs):
        tokens = inst_lines[j + 1].split()
        p = 0
        n_ops = int(tokens[p]); p += 1

        for local_op_id in range(n_ops):
            k = int(tokens[p]); p += 1
            m = int(tokens[p]) - 1
            dur = float(tokens[p + 1])
            p += 4 * k
            rows.append([j, local_op_id, m, dur])

    with open(OUT_DIR / "rescheduled_actions.csv", "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["job_id", "op_id", "mach_id", "op_time"])
        w.writerows(rows)

    print(f"✅ rescheduled_actions.csv written ({len(rows)} ops)")

# ============================================================
# STEP 4 — MERGE
# ============================================================

from merge_schedule import merge_schedule

# ============================================================
# GANTT PLOTTING (AGV CAPACITY-AWARE)
# ============================================================
def plot_schedule_json(json_path, agv_count, title, save_path):
    tasks = json.loads(Path(json_path).read_text())
    if not tasks:
        print("⚠ Empty schedule, skipping plot")
        return

    df = pd.DataFrame(tasks)

    # ------------------------------------------------------------
    # Distribute AGV tasks across AGV lanes (capacity-based)
    # ------------------------------------------------------------
    agv_free = [0.0] * max(1, agv_count)
    rows = []

    for _, r in df.iterrows():
        if r["Robot_id"] == "AGV":
            idx = min(range(len(agv_free)), key=lambda i: agv_free[i])
            agv_free[idx] = r["end_time"]
            res = f"AGV_{idx+1}"
        else:
            res = r["Robot_id"]

        rows.append({
            "start": r["start_time"],
            "end": r["end_time"],
            "job": int(r["job"]),
            "task": int(r["task"]),
            "resource": res
        })

    plot_df = pd.DataFrame(rows)

    # ------------------------------------------------------------
    # Y-axis mapping
    # ------------------------------------------------------------
    resources = sorted(plot_df["resource"].unique())
    y_map = {r: i for i, r in enumerate(resources)}

    # ------------------------------------------------------------
    # Consistent job → color mapping (GLOBAL & DETERMINISTIC)
    # ------------------------------------------------------------
    JOB_CMAP = plt.cm.tab20  # up to 20 distinct jobs

    def job_color(job_id):
        return JOB_CMAP(job_id % JOB_CMAP.N)

    # ------------------------------------------------------------
    # Plot
    # ------------------------------------------------------------
    fig, ax = plt.subplots(figsize=(16, 8))

    for _, r in plot_df.iterrows():
        ax.barh(
            y=y_map[r["resource"]],
            width=r["end"] - r["start"],
            left=r["start"],
            height=0.6,
            color=job_color(r["job"]),
            edgecolor="black"
        )
        ax.text(
            r["start"] + (r["end"] - r["start"]) / 2,
            y=y_map[r["resource"]],
            s=f"J{r['job']}/T{r['task']}",
            ha="center",
            va="center",
            fontsize=8
        )

    # ------------------------------------------------------------
    # Formatting
    # ------------------------------------------------------------
    ax.set_yticks(list(y_map.values()))
    ax.set_yticklabels(list(y_map.keys()))
    ax.set_xlabel("Time")
    ax.set_ylabel("Resources")
    ax.set_title(title)
    ax.grid(True, axis="x", linestyle="--", alpha=0.5)

    plt.tight_layout()
    plt.savefig(save_path, bbox_inches="tight")
    plt.close()

    print(f"📊 Gantt saved → {save_path}")


# ============================================================
# MQTT CALLBACK
# ============================================================

def on_snapshot(client, userdata, msg):
    stamp = json.loads(msg.payload.decode())
    event = stamp.get("event_type", "").upper()
    agv = update_agv_count(event)

    print(f"\n🚜 EVENT={event} | AGVs={agv}")

    uns = json.loads(Path(UNSCHEDULED_JOBS).read_text())
    runnable = extract_runnable_tasks(stamp, uns, agv)

    build_fjs(runnable, agv)
    reschedule_to_csv()

    ts = int(stamp["timestamp"])
    out_json = OUT_DIR / f"merged_schedule_t{ts}.json"

    merged = merge_schedule(
        original_schedule=ORIGINAL_SCHEDULE,
        stamp_obj=stamp,
        rescheduled_csv=OUT_DIR / "rescheduled_actions.csv",
        job_map_path=OUT_DIR / "job_map.json",
        task_map_path=OUT_DIR / "task_map.json",
        unscheduled_jobs=UNSCHEDULED_JOBS,
        out_path=out_json
    )

    plot_schedule_json(
        json_path=out_json,
        agv_count=agv,
        title=f"Rescheduled @ t={ts} (AGVs={agv})",
        save_path=OUT_DIR / f"gantt_reschedule_t{ts}.pdf"
    )

    client.publish(SCHEDULE_TOPIC, json.dumps(merged, indent=2))
    print("📤 Published MERGED schedule to Unity")

# ============================================================
# MAIN
# ============================================================

client = mqtt.Client()
client.on_message = on_snapshot
client.connect(MQTT_BROKER, MQTT_PORT)
client.subscribe(SNAPSHOT_TOPIC)

print("🟢 MQTT Rescheduler running")
client.loop_forever()
'''
# ============================================================
# mqtt_rescheduler.py  (ALL-IN-ONE SCRIPT)
# DANMO-PPO RESCHEDULING PIPELINE (MATCHES YOUR ORIGINAL)
#
# Uses SAME file names / paths you provided:
#   unscheduled_jobs_2.json
#   scheduled_job_flat_sorted.json         (original baseline schedule, used for busy timing)
#   reschedule_outputs/instance.fjs
#   reschedule_outputs/rescheduled_actions.csv
#   reschedule_outputs/scheduled_job.csv
#   reschedule_outputs/scheduled_job_flat_sorted.json   (NEW schedule published to Unity)
#   saved_models/ppo_DANMO_10x5.pt
#
# Also:
#   - preserves precedence INSIDE each job
#   - PPO decides operation ordering (interleaves jobs like your original method)
#   - builds start/end times using the SAME availability logic (machine_available/job_available)
#   - initializes availability from snapshot timestamp + BUSY ops (looked up in ORIGINAL schedule json)
#   - plots a Gantt chart and saves PDF per snapshot
# ============================================================

import os, json, re, csv, math, random
from pathlib import Path
from dataclasses import dataclass
from typing import List, Tuple, Optional, Dict

import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.distributions.categorical import Categorical

import pandas as pd
import matplotlib.pyplot as plt
import paho.mqtt.client as mqtt

# ============================================================
# CONFIG (SAME AS YOUR SCRIPT)
# ============================================================

MQTT_BROKER = "127.0.0.1"
MQTT_PORT = 1884

SNAPSHOT_TOPIC = "state/snapshot"
SCHEDULE_TOPIC = "schedule/update"

UNSCHEDULED_JOBS = "unscheduled_jobs_2.json"
ORIGINAL_SCHEDULE = "scheduled_job_flat_sorted.json"

PPO_CKPT = "saved_models/ppo_DANMO_10x5.pt"

OUT_DIR = Path("reschedule_outputs")
OUT_DIR.mkdir(exist_ok=True)

STATE_FILE = Path("agv_state.json")

ALPHA = 0.8
BETA = 0.2

device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

# ============================================================
# SMALL UTILS
# ============================================================

def parse_secs(x) -> float:
    if isinstance(x, (int, float)):
        return float(x)
    m = re.search(r"([\d.]+)", str(x))
    if not m:
        raise ValueError(f"Cannot parse duration: {x}")
    return float(m.group(1))

def load_agv_count():
    if not STATE_FILE.exists():
        STATE_FILE.write_text(json.dumps({"agv_count": 1}))
    return json.loads(STATE_FILE.read_text())["agv_count"]

def save_agv_count(c):
    STATE_FILE.write_text(json.dumps({"agv_count": c}))

def update_agv_count(event):
    c = load_agv_count()
    if event == "AGV_DOWN":
        c = max(0, c - 1)
    elif event == "AGV_UP":
        c += 1
    save_agv_count(c)
    return c

# ============================================================
# LOAD UNSCHEDULED LOOKUPS (Robot_id + operation + duration)
# ============================================================

_unscheduled_jobs = json.loads(Path(UNSCHEDULED_JOBS).read_text(encoding="utf-8"))

op_lookup: Dict[Tuple[int,int], dict] = {}
dur_lookup: Dict[Tuple[int,int], float] = {}
for job_entry in _unscheduled_jobs:
    jid = int(job_entry["job"])
    for t in job_entry["tasks"]:
        tid = int(t["task"])
        op_lookup[(jid, tid)] = {"Robot_id": t["Robot_id"], "operation": t["operation"]}
        dur_lookup[(jid, tid)] = parse_secs(t["operation"]["duration"])

# ============================================================
# MODEL BRICK (YOUR PARSER + ENV + PPO NET) - INFERENCE ONLY
# ============================================================

@dataclass
class OpCandidate:
    machine_id: int
    t_min: float
    t_max: float
    e_stamp: float  # fraction (0.12 etc.)

@dataclass
class Operation:
    id_in_job: int
    candidates: List[OpCandidate]

@dataclass
class Job:
    job_id: int
    operations: List[Operation]

@dataclass
class FJSPInstance:
    jobs: List[Job]
    n_machines: int
    makespan_scale: float = 1.0
    energy_scale: float = 1.0

def estimate_max_makespan(instance: FJSPInstance):
    total = 0.0
    for job in instance.jobs:
        for op in job.operations:
            t_min = min(c.t_min for c in op.candidates)
            total += t_min
    return max(total, 1e-6)

def estimate_max_energy(instance: FJSPInstance):
    total = 0.0
    for job in instance.jobs:
        for op in job.operations:
            e_max = max(((c.t_max - ((c.t_min + c.t_max) / 2) + 1) * (c.e_stamp * 100)) for c in op.candidates)
            total += e_max
    return max(total, 1e-6)

def parse_instance(path: Path) -> FJSPInstance:
    lines = path.read_text(encoding="utf-8").strip().splitlines()
    n_jobs, n_machines, _ = list(map(int, lines[0].split()))

    jobs: List[Job] = []
    for j_idx, line in enumerate(lines[1:]):
        tokens = line.replace("x", " ").split()
        ptr = 0
        n_ops = int(tokens[ptr]); ptr += 1

        operations: List[Operation] = []
        for o in range(n_ops):
            k = int(tokens[ptr]); ptr += 1
            candidates: List[OpCandidate] = []
            for _ in range(k):
                m_id = int(tokens[ptr]); t_min = float(tokens[ptr+1]); t_max = float(tokens[ptr+2]); e = float(tokens[ptr+3])
                ptr += 4
                candidates.append(OpCandidate(m_id - 1, t_min, t_max, e / 100.0))
            operations.append(Operation(o, candidates))
        jobs.append(Job(j_idx, operations))

    inst = FJSPInstance(jobs, n_machines)
    inst.makespan_scale = estimate_max_makespan(inst)
    inst.energy_scale = estimate_max_energy(inst)
    return inst

class FJSPEnv:
    """
    Your discrete-event simulator (kept compatible with your checkpoint).
    """
    def __init__(self, alpha: float = 0.5, beta: float = 0.5):
        self.in_process: List[Tuple[int, float]] = []
        self.alpha = alpha
        self.beta = beta
        self.inst: Optional[FJSPInstance] = None
        self.cur_time = 0.0
        self.m_free: List[float] = []
        self.op_status: List[int] = []
        self.op_dur: List[float] = []
        self.op_energy: List[float] = []
        self.pred_remaining: List[int] = []
        self.n_ops_total = 0
        self.makespan = 0.0
        self.energy = 0.0
        self.prev_job = 0

    def _flatten_ops(self) -> List[Operation]:
        return [op for job in self.inst.jobs for op in job.operations]

    def _op_global_index(self, job_id: int, local_op_id: int) -> int:
        idx = 0
        for j in range(job_id):
            idx += len(self.inst.jobs[j].operations)
        return idx + local_op_id

    def _locate(self, global_idx: int) -> Tuple[int, int]:
        cum = 0
        for j, job in enumerate(self.inst.jobs):
            if cum + len(job.operations) > global_idx:
                return j, global_idx - cum
            cum += len(job.operations)
        raise IndexError

    def reset(self, inst: FJSPInstance):
        self.inst = inst
        self.cur_time = 0.0
        self.m_free = [0.0] * inst.n_machines
        ops = self._flatten_ops()
        self.n_ops_total = len(ops)
        self.op_status = [0] * self.n_ops_total
        self.op_dur = [0.0] * self.n_ops_total
        self.op_energy = [0.0] * self.n_ops_total
        self.in_process = []
        self.prev_job = 0

        # sequential precedence: each op (except first) has 1 predecessor
        self.pred_remaining = []
        for job in inst.jobs:
            for op_i, _ in enumerate(job.operations):
                self.pred_remaining.append(0 if op_i == 0 else 1)

        # mark first ops ready
        for job in inst.jobs:
            fidx = self._op_global_index(job.job_id, 0)
            self.op_status[fidx] = 1

        return self._get_state()

    def _get_state(self):
        ops = self._flatten_ops()
        n_ops = len(ops)
        n_m = self.inst.n_machines
        L = n_ops + n_m

        feat_list = []
        # op nodes
        for g_idx, op in enumerate(ops):
            status = self.op_status[g_idx]
            pred_left = self.pred_remaining[g_idx]
            cand0 = op.candidates[0]
            t_min = cand0.t_min
            e_st = cand0.e_stamp
            feat_list.append([0, status, pred_left, t_min, e_st])

        # machine nodes
        for m in range(n_m):
            busy = 1 if self.m_free[m] > self.cur_time else 0
            avail = (self.m_free[m] - self.cur_time) if busy else 0.0
            feat_list.append([1, busy, 0, avail, 0])

        x = torch.tensor(feat_list, dtype=torch.float32, device=device)
        ready_ops = torch.tensor([1 if s == 1 else 0 for s in self.op_status], device=device)

        pair_mask = torch.zeros(n_ops, n_m, dtype=torch.bool, device=device)

        # feasible if op ready and machine is in candidates and machine free at cur_time
        for op_idx, op in enumerate(ops):
            if self.op_status[op_idx] != 1:
                continue
            for cand in op.candidates:
                m = cand.machine_id
                if self.m_free[m] <= self.cur_time:
                    pair_mask[op_idx, m] = True

        # if no feasible pairs, advance time to next finish until feasible or done
        if torch.all(~pair_mask):
            vals = sorted(set(self.m_free))
            for t in vals:
                self.cur_time = t
                pair_mask[:] = False
                for op_idx, op in enumerate(ops):
                    if self.op_status[op_idx] != 1:
                        continue
                    for cand in op.candidates:
                        m = cand.machine_id
                        if self.m_free[m] <= self.cur_time:
                            pair_mask[op_idx, m] = True
                if not torch.all(~pair_mask):
                    break

        return x, ready_ops, pair_mask

    def step(self, action: Tuple[int, int]):
        op_idx, m_idx = action
        assert self.op_status[op_idx] == 1, "op not ready"
        assert self.m_free[m_idx] <= self.cur_time, "machine busy"

        prev_makespan = max(self.m_free)
        prev_energy = sum(self.op_energy)

        op = self._flatten_ops()[op_idx]
        cand = next(c for c in op.candidates if c.machine_id == m_idx)

        dur = (cand.t_min + cand.t_max) / 2.0
        energy = (cand.t_max - dur + 1) * (cand.e_stamp * 100)

        start_t = self.cur_time
        finish_t = start_t + dur

        self.m_free[m_idx] = finish_t
        self.op_status[op_idx] = 2
        self.op_dur[op_idx] = dur
        self.op_energy[op_idx] = energy
        self.in_process.append((op_idx, finish_t))

        job_id, _ = self._locate(op_idx)

        # keep compatibility with your checkpoint behavior
        if self.prev_job == job_id:
            mx = max(self.m_free)
            self.m_free = [mx] * len(self.m_free)
        self.prev_job = job_id

        # complete finished ops and release successors
        # (advance time when necessary, same style as your script)
        for op_i, ft in self.in_process[:]:
            if ft <= self.cur_time:
                self.op_status[op_i] = 3
                j, loc = self._locate(op_i)
                if loc + 1 < len(self.inst.jobs[j].operations):
                    next_g = self._op_global_index(j, loc + 1)
                    self.pred_remaining[next_g] -= 1
                    if self.pred_remaining[next_g] == 0:
                        self.op_status[next_g] = 1
                self.in_process.remove((op_i, ft))

        while (all(s != 1 for s in self.op_status) and not all(s == 3 for s in self.op_status)):
            if self.in_process:
                finish_times = sorted(set(ft for _, ft in self.in_process))
                self.cur_time = finish_times[0]
            for op_i, ft in self.in_process[:]:
                if ft <= self.cur_time:
                    self.op_status[op_i] = 3
                    j, loc = self._locate(op_i)
                    if loc + 1 < len(self.inst.jobs[j].operations):
                        next_g = self._op_global_index(j, loc + 1)
                        self.pred_remaining[next_g] -= 1
                        if self.pred_remaining[next_g] == 0:
                            self.op_status[next_g] = 1
                    self.in_process.remove((op_i, ft))

        done = all(s == 3 for s in self.op_status)

        self.makespan = max(self.m_free)
        self.energy = sum(self.op_energy)

        new_makespan = self.makespan
        new_energy = self.energy

        delta_makespan = new_makespan - prev_makespan
        delta_energy = new_energy - prev_energy

        makespan_norm = delta_makespan / (self.inst.makespan_scale + 1e-6)
        energy_norm = delta_energy / (self.inst.energy_scale + 1e-6)

        reward = -(self.alpha * makespan_norm + self.beta * energy_norm)
        return self._get_state(), reward, done, {}

class SelfAttnBlock(nn.Module):
    def __init__(self, d_model: int, n_heads: int):
        super().__init__()
        self.mha = nn.MultiheadAttention(d_model, n_heads, batch_first=True)
        self.ff = nn.Sequential(
            nn.LayerNorm(d_model),
            nn.Linear(d_model, 4 * d_model),
            nn.GELU(),
            nn.Linear(4 * d_model, d_model),
        )

    def forward(self, x, mask=None):
        attn_out, _ = self.mha(x, x, x, key_padding_mask=mask)
        x = x + attn_out
        x = x + self.ff(x)
        return x

class DualAttentionNet(nn.Module):
    def __init__(self, d_model=128, n_heads=8):
        super().__init__()
        self.in_proj = nn.Linear(5, d_model)
        self.block1 = SelfAttnBlock(d_model, n_heads)

        self.cross_q = nn.Linear(d_model, d_model)
        self.cross_k = nn.Linear(d_model, d_model)
        self.cross_v = nn.Linear(d_model, d_model)
        self.d_model = d_model

        self.W_op = nn.Linear(d_model, d_model, bias=False)
        self.W_m = nn.Linear(d_model, d_model, bias=False)
        self.v = nn.Parameter(torch.randn(d_model))

        self.value_mlp = nn.Sequential(
            nn.Linear(d_model, d_model),
            nn.ReLU(),
            nn.Linear(d_model, 1),
        )

    def forward(self, x, n_ops, pair_mask):
        """
        x: (B, L, 5)
        pair_mask: (B, n_ops, n_m) bool
        returns log_probs over flattened (op,m) and value
        """
        B, L, _ = x.size()
        n_m = L - n_ops

        h = self.in_proj(x)
        h = self.block1(h)

        h_ops, h_macs = h[:, :n_ops], h[:, n_ops:]

        Q = self.cross_q(h_ops)
        K = self.cross_k(h_macs)
        V = self.cross_v(h_macs)

        attn = torch.matmul(Q, K.transpose(-2, -1)) / math.sqrt(self.d_model)
        attn = F.softmax(attn, dim=-1)
        h_ops = h_ops + torch.matmul(attn, V)

        op_proj = self.W_op(h_ops)
        mac_proj = self.W_m(h_macs)

        logits = torch.einsum("bod,bmd,d->bom", op_proj, mac_proj, self.v)
        logits.masked_fill_(~pair_mask, float("-inf"))

        log_probs = F.log_softmax(logits.view(B, -1), dim=-1)

        g = h.mean(1)
        value = self.value_mlp(g).squeeze(-1)
        return log_probs, value

class PPOAgent:
    def __init__(self, d_model=128, n_heads=8):
        self.net = DualAttentionNet(d_model, n_heads).to(device)

    def select_action(self, state, greedy: bool = True):
        x, ready_mask, pair_mask = state
        x = x.unsqueeze(0)
        pair_mask_b = pair_mask.unsqueeze(0)

        log_probs, value = self.net(x, ready_mask.size(0), pair_mask_b)
        log_probs = log_probs.view(1, -1)

        probs = F.softmax(log_probs, dim=-1)
        dist = Categorical(probs=probs)

        if greedy:
            a = probs.argmax(dim=-1)
        else:
            a = dist.sample()

        return a.item(), dist.log_prob(a).item(), value.item()

# ============================================================
# RESCHEDULING PIPELINE (MATCHES YOUR ORIGINAL FLOW)
# ============================================================

def extract_remaining_by_job(stamp, agv_count):
    """
    dict[orig_job] -> list of (task_id, Robot_id, duration) in precedence order.
    Stops a job at first AGV op if agv_count==0 (blocks rest).
    """
    remaining = {}

    for j in stamp.get("jobs", []):
        jid = int(j["job"])
        pending = sorted(
            [t for t in j.get("tasks", []) if str(t.get("state", "")).upper() == "NOT_STARTED"],
            key=lambda x: int(x["task"])
        )
        if not pending:
            continue

        ops = []
        for t in pending:
            tid = int(t["task"])
            rid = str(t["Robot_id"])

            if rid == "AGV" and agv_count == 0:
                break

            ops.append((tid, rid, dur_lookup[(jid, tid)]))

        if ops:
            remaining[jid] = ops

    return remaining

def build_instance_fjs(remaining_by_job, agv_count):
    """
    Machine indexing EXACTLY like your original capacity-based builder:
      1..agv_count         -> AGVs
      agv_count+1          -> RightArm
      agv_count+2          -> Conveyer
      agv_count+3          -> LeftArm
    """
    orig_jobs = sorted(remaining_by_job.keys())
    task_map = {}

    n_machines = agv_count + 3
    lines = [f"{len(orig_jobs)}\t{n_machines}\t1"]

    for new_j, orig_j in enumerate(orig_jobs):
        ops = sorted(remaining_by_job[orig_j], key=lambda x: x[0])
        task_map[str(new_j)] = [tid for (tid, _, _) in ops]

        parts = [str(len(ops))]
        for (tid, rid, dur) in ops:
            if rid == "AGV":
                machines = list(range(1, agv_count + 1)) if agv_count > 0 else []
            elif rid == "RightArm":
                machines = [agv_count + 1]
            elif rid == "Conveyer":
                machines = [agv_count + 2]
            elif rid == "LeftArm":
                machines = [agv_count + 3]
            else:
                raise ValueError(f"Unknown Robot_id {rid}")

            parts.append(str(len(machines)))
            for m in machines:
                parts.extend([str(m), f"{dur:.2f}", f"{dur:.2f}", "0"])

        lines.append("\t".join(parts))

    (OUT_DIR / "instance.fjs").write_text("\n".join(lines) + "\n", encoding="utf-8")
    (OUT_DIR / "job_map.json").write_text(json.dumps(orig_jobs, indent=2), encoding="utf-8")
    (OUT_DIR / "task_map.json").write_text(json.dumps(task_map, indent=2), encoding="utf-8")

def rollout_and_save_actions_csv(data_file, ckpt_path, out_csv_path):
    inst = parse_instance(Path(data_file))
    env = FJSPEnv(ALPHA, BETA)

    agent = PPOAgent()
    state_dict = torch.load(ckpt_path, map_location=device)
    agent.net.load_state_dict(state_dict)
    agent.net.eval()

    state = env.reset(inst)
    done = False
    rows = []  # [env_id, job_id, op_id, mach_id, op_time]
    env_id = 0

    while not done:
        with torch.no_grad():
            action_flat, _, _ = agent.select_action(state, greedy=True)

        n_m = inst.n_machines
        op_idx, m_idx = divmod(action_flat, n_m)

        job_id, op_id = env._locate(op_idx)

        op = env._flatten_ops()[op_idx]
        cand = next(c for c in op.candidates if c.machine_id == m_idx)
        dur = (cand.t_min + cand.t_max) / 2.0

        rows.append([env_id, int(job_id), int(op_id), int(m_idx), float(f"{dur:.2f}")])
        state, _, done, _ = env.step((op_idx, m_idx))

    with open(out_csv_path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["env_id", "job_id", "op_id", "mach_id", "op_time"])
        w.writerows(rows)

def load_original_schedule_list():
    p = Path(ORIGINAL_SCHEDULE)
    if not p.exists():
        return []
    obj = json.loads(p.read_text(encoding="utf-8"))
    if isinstance(obj, dict) and "schedule" in obj:
        obj = obj["schedule"]
    if not isinstance(obj, list):
        return []
    return obj

def extract_busy_keys_from_stamp(stamp):
    busy = set()
    for j in stamp.get("jobs", []):
        jid = int(j["job"])
        for t in j.get("tasks", []):
            state = str(t.get("state", "")).upper()
            if state == "BUSY" or state == "IN_PROGRESS" or state == "RUNNING":
                busy.add((jid, int(t["task"])))
    return busy

def init_availability_from_busy(ts, agv_count, stamp):
    """
    Initialize machine_available & job_available at absolute time ts.
    For BUSY tasks: use their end_time from ORIGINAL_SCHEDULE (if found).
    """
    base_time = float(ts)

    # machine indices in this reduced instance:
    #   0..agv_count-1       AGVs
    #   agv_count            RightArm
    #   agv_count+1          Conveyer
    #   agv_count+2          LeftArm
    machine_available = {}
    job_available = {}

    # default: all machines available at ts
    for m in range(agv_count + 3):
        machine_available[m] = base_time

    orig = load_original_schedule_list()
    by_jt = {(int(o["job"]), int(o["task"])): o for o in orig}

    busy_keys = extract_busy_keys_from_stamp(stamp)

    # assign busy AGV ops to AGV lanes (earliest-free heuristic)
    agv_lane_free = [base_time] * max(1, agv_count)

    for (jid, tid) in sorted(busy_keys):
        o = by_jt.get((jid, tid))
        if not o:
            # if we can't find it, be conservative: block the job until ts
            job_available[jid] = max(job_available.get(jid, base_time), base_time)
            continue

        rid = str(o["Robot_id"])
        et = float(o["end_time"])
        job_available[jid] = max(job_available.get(jid, base_time), et)

        if rid == "AGV":
            if agv_count <= 0:
                continue
            lane = min(range(agv_count), key=lambda i: agv_lane_free[i])
            agv_lane_free[lane] = max(agv_lane_free[lane], et)
        elif rid == "RightArm":
            machine_available[agv_count] = max(machine_available.get(agv_count, base_time), et)
        elif rid == "Conveyer":
            machine_available[agv_count + 1] = max(machine_available.get(agv_count + 1, base_time), et)
        elif rid == "LeftArm":
            machine_available[agv_count + 2] = max(machine_available.get(agv_count + 2, base_time), et)

    # commit AGV lanes
    if agv_count > 0:
        for i in range(agv_count):
            machine_available[i] = max(machine_available.get(i, base_time), agv_lane_free[i])

    return base_time, machine_available, job_available

def build_scheduled_job_csv(actions_csv, scheduled_csv, base_time, machine_available, job_available):
    """
    SAME AS YOUR ORIGINAL scheduled_job.csv builder, but:
      - starts from base_time (snapshot timestamp)
      - uses initial machine/job availability from BUSY ops
    """
    df = pd.read_csv(actions_csv)

    schedule = []
    for _, row in df.iterrows():
        job_id = int(row["job_id"])
        mach_id = int(row["mach_id"])
        op_id = int(row["op_id"])
        op_time = float(row["op_time"])

        start_time = max(machine_available.get(mach_id, base_time),
                         job_available.get(job_id, base_time))
        end_time = start_time + op_time

        machine_available[mach_id] = end_time
        job_available[job_id] = end_time

        schedule.append({
            "env_id": int(row["env_id"]),
            "job_id": job_id,
            "op_id": op_id,
            "mach_id": mach_id,
            "start_time": start_time,
            "end_time": end_time
        })

    pd.DataFrame(schedule).to_csv(scheduled_csv, index=False)

def scheduled_csv_to_flat_json(scheduled_csv, job_map_path, task_map_path, out_json_path):
    """
    SAME AS YOUR ORIGINAL JSON builder:
      scheduled_job.csv + op_lookup -> scheduled_job_flat_sorted.json
    plus we keep mach_id inside entries for plotting AGV lanes.
    """
    job_map = json.loads(Path(job_map_path).read_text(encoding="utf-8"))
    task_map = json.loads(Path(task_map_path).read_text(encoding="utf-8"))
    df = pd.read_csv(scheduled_csv)

    tasks_output = []
    for _, row in df.iterrows():
        new_job = int(row["job_id"])
        new_op = int(row["op_id"])
        orig_job = int(job_map[new_job])
        orig_task = int(task_map[str(new_job)][new_op])

        info = op_lookup[(orig_job, orig_task)]

        task_entry = {
            "job": orig_job,
            "task": orig_task,
            "Robot_id": info["Robot_id"],
            "start_time": float(row["start_time"]),
            "end_time": float(row["end_time"]),
            "operation": info["operation"],
            "mach_id": int(row["mach_id"]),  # kept for plotting (Unity can ignore extra fields)
        }
        tasks_output.append(task_entry)

    tasks_output = sorted(tasks_output, key=lambda x: x["start_time"])
    Path(out_json_path).write_text(json.dumps(tasks_output, indent=2), encoding="utf-8")
    return tasks_output

# ============================================================
# GANTT -> PDF (consistent job colors)
# ============================================================

def plot_schedule_json(json_path, agv_count, title, save_path):
    tasks = json.loads(Path(json_path).read_text(encoding="utf-8"))
    if not tasks:
        print("⚠ Empty schedule, skipping plot")
        return

    df = pd.DataFrame(tasks)

    rows = []
    for _, r in df.iterrows():
        rid = r["Robot_id"]
        if rid == "AGV":
            mid = int(r.get("mach_id", 0))
            if agv_count > 0 and 0 <= mid < agv_count:
                res = f"AGV_{mid + 1}"
            else:
                res = "AGV_1"
        else:
            res = rid

        rows.append({
            "start": float(r["start_time"]),
            "end": float(r["end_time"]),
            "job": int(r["job"]),
            "task": int(r["task"]),
            "resource": res
        })

    plot_df = pd.DataFrame(rows)
    resources = sorted(plot_df["resource"].unique())
    y_map = {r: i for i, r in enumerate(resources)}

    JOB_CMAP = plt.cm.tab20
    def job_color(j): return JOB_CMAP(j % JOB_CMAP.N)

    fig, ax = plt.subplots(figsize=(16, 8))
    for _, r in plot_df.iterrows():
        ax.barh(
            y=y_map[r["resource"]],
            width=r["end"] - r["start"],
            left=r["start"],
            height=0.6,
            color=job_color(r["job"]),
            edgecolor="black"
        )
        ax.text(
            r["start"] + (r["end"] - r["start"]) / 2,
            y=y_map[r["resource"]],
            s=f"J{r['job']}/T{r['task']}",
            ha="center",
            va="center",
            fontsize=8
        )

    ax.set_yticks(list(y_map.values()))
    ax.set_yticklabels(list(y_map.keys()))
    ax.set_xlabel("Time")
    ax.set_ylabel("Resources")
    ax.set_title(title)
    ax.grid(True, axis="x", linestyle="--", alpha=0.5)

    plt.tight_layout()
    plt.savefig(save_path, bbox_inches="tight")
    plt.close()

    print(f"📊 Gantt saved → {save_path}")

# ============================================================
# MQTT CALLBACK
# ============================================================

def on_snapshot(client, userdata, msg):
    stamp = json.loads(msg.payload.decode())
    event = str(stamp.get("event_type", "")).upper()
    agv_count = update_agv_count(event)

    ts = float(stamp.get("timestamp", 0.0))
    print(f"\n🚜 EVENT={event} | AGVs={agv_count} | ts={ts}")

    remaining_by_job = extract_remaining_by_job(stamp, agv_count)
    if not remaining_by_job:
        print("⚠ No NOT_STARTED tasks to reschedule")
        client.publish(SCHEDULE_TOPIC, json.dumps([], indent=2))
        return

    # 1) Build FJS instance (same output names)
    build_instance_fjs(remaining_by_job, agv_count)

    # 2) PPO rollout -> rescheduled_actions.csv (same name)
    actions_csv = OUT_DIR / "rescheduled_actions.csv"
    rollout_and_save_actions_csv(
        data_file=str(OUT_DIR / "instance.fjs"),
        ckpt_path=PPO_CKPT,
        out_csv_path=str(actions_csv),
    )

    # 3) Initialize availability at ts using BUSY ops from original schedule
    base_time, machine_avail, job_avail = init_availability_from_busy(ts, agv_count, stamp)

    # 4) Build scheduled_job.csv using SAME logic as your original script
    scheduled_csv = OUT_DIR / "scheduled_job.csv"
    build_scheduled_job_csv(
        actions_csv=actions_csv,
        scheduled_csv=scheduled_csv,
        base_time=base_time,
        machine_available=machine_avail,
        job_available=job_avail,
    )

    # 5) CSV -> JSON (same logic as your original JSON builder)
    out_json = OUT_DIR / "scheduled_job_flat_sorted.json"
    schedule_json = scheduled_csv_to_flat_json(
        scheduled_csv=scheduled_csv,
        job_map_path=OUT_DIR / "job_map.json",
        task_map_path=OUT_DIR / "task_map.json",
        out_json_path=out_json,
    )

    # 6) Plot Gantt PDF
    out_pdf = OUT_DIR / f"gantt_reschedule_t{int(ts)}.pdf"
    plot_schedule_json(
        json_path=out_json,
        agv_count=agv_count,
        title=f"Rescheduled @ t={int(ts)} (AGVs={agv_count})",
        save_path=out_pdf
    )

    # 7) Publish to Unity
    client.publish(SCHEDULE_TOPIC, json.dumps(schedule_json, indent=2))
    print("📤 Published schedule to Unity")

# ============================================================
# MAIN
# ============================================================

if __name__ == "__main__":
    # quick checks
    if not Path(PPO_CKPT).exists():
        raise FileNotFoundError(f"Missing PPO checkpoint: {PPO_CKPT}")
    if not Path(UNSCHEDULED_JOBS).exists():
        raise FileNotFoundError(f"Missing: {UNSCHEDULED_JOBS}")

    client = mqtt.Client()
    client.on_message = on_snapshot
    client.connect(MQTT_BROKER, MQTT_PORT)
    client.subscribe(SNAPSHOT_TOPIC)

    print("🟢 MQTT Rescheduler running (ALL-IN-ONE, original pipeline)")
    client.loop_forever()
