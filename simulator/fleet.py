"""Simulation-only multi-machine construction scheduler.

A building-pad job is a dependency graph of tasks (excavate -> grade -> compact -> sign-off -> walls).
The scheduler assigns each ready task to the nearest healthy machine of the right type and
reassigns work, keeping its progress, when a machine faults. Simulated workers repair
stopped machines. A survey drone inspects every
finished step against tolerance; failed steps are reworked and a supervisor signs off the foundation.
"""

import heapq
import math
import random
import threading
import time
import uuid

BREAKDOWN_SEVERITY = 0.8
ARRIVE_DISTANCE = 0.02
EVENT_LIMIT = 10
CELL = 0.5
FIELD_HALF = 90.0
MAX_SITES = 4
MIN_DIMENSION, MAX_DIMENSION = 8.0, 36.0
MIN_HEIGHT, MAX_HEIGHT = 2.0, 10.0
DRONE_HOME = (16.0, -13.0)
DRONE_SPEED = 9.0
DRONE_ALTITUDE = 10.0
SCAN_SECONDS = 3.0
DEFECT_CHANCE = 0.25
PASS_FRACTION = 0.95
REWORK_FRACTION = 0.4
FAST_FORWARD = 4
MAX_SIM_STEP = 0.25
CLEARANCE = 0.2
ROUTE_SAMPLES = 16

# Horizontal bounding circles include the visual machine in its stowed or working pose.
TRAVEL_RADIUS = {"excavator": 2.5, "dozer": 3.1, "roller": 2.8, "wall_placer": 2.6, "worker": 0.5}
WORKER_RADIUS = 0.5
WORKER_SPEED = 1.4
REPAIR_SECONDS = 20.0
RANDOM_FAULT_RATE = 1.0 / 600.0
WORK_RADIUS = {"excavator": 6.9, "dozer": 3.1, "roller": 2.8, "wall_placer": 8.0}

# kind: (noise sigma, tolerance, defect offset, unit); heights in mm, compaction shortfall in 0.1 % density
QUALITY = {
    "excavate": (60.0, 150.0, 300.0, "mm"),
    "grade": (20.0, 50.0, 120.0, "mm"),
    "compact": (6.0, 5.0, 60.0, "0.1%"),
    "wall": (15.0, 50.0, 90.0, "mm"),
}
# type: (label, travel speed m/s)
MACHINE_TYPES = {
    "excavator": ("EXCAVATOR", 2.0),
    "dozer": ("DOZER", 2.5),
    "roller": ("ROLLER", 2.0),
    "wall_placer": ("WALL PLACER", 1.8),
    "worker": ("WORKER", WORKER_SPEED),
}
KIND_TO_TYPE = {"excavate": "excavator", "grade": "dozer", "compact": "roller", "wall": "wall_placer"}

FLEET = [
    ("EX-1", "excavator", -18.0, -20.0),
    ("EX-2", "excavator", -12.0, -20.0),
    ("DZ-1", "dozer", -6.0, -20.0),
    ("RL-1", "roller", 0.5, -20.0),
    ("WP-1", "wall_placer", 6.5, -20.0),
    ("WP-2", "wall_placer", 12.5, -20.0),
]

def rotate_point(site, x, z, inverse=False):
    angle = math.radians(site.get("rotation", 0.0)) * (-1 if inverse else 1)
    c, s = math.cos(angle), math.sin(angle)
    dx, dz = x - site["x"], z - site["z"]
    return site["x"] + c * dx + s * dz, site["z"] - s * dx + c * dz


def rectangles_overlap(a, b, margin=0.0):
    """Separating-axis check for two oriented footprints, expanded by margin."""
    for site in (a, b):
        angle = math.radians(site.get("rotation", 0.0))
        for axis in ((math.cos(angle), -math.sin(angle)), (math.sin(angle), math.cos(angle))):
            def projected(rect):
                theta = math.radians(rect.get("rotation", 0.0))
                ux, uz = (math.cos(theta), -math.sin(theta)), (math.sin(theta), math.cos(theta))
                return ((rect["width"] / 2 + margin) * abs(ux[0] * axis[0] + ux[1] * axis[1])
                        + (rect["length"] / 2 + margin) * abs(uz[0] * axis[0] + uz[1] * axis[1]))
            center = abs((b["x"] - a["x"]) * axis[0] + (b["z"] - a["z"]) * axis[1])
            if center >= projected(a) + projected(b):
                return False
    return True


class Fleet:
    def __init__(self, clock=time.monotonic, seed=7):
        self.clock = clock
        self.seed = seed
        self.lock = threading.Lock()
        self.session = uuid.uuid4().hex
        self.revision = 0
        self.sites = []
        self.next_site = 1
        self.reset_locked()

    def reset_locked(self):
        self.last = self.clock()
        self.running = False
        self.speed = 1
        self.elapsed = 0.0
        self.reassignments = 0
        self.events = []
        self.rng = random.Random(self.seed)
        self.fault_rng = random.Random(self.seed + 1)
        self.random_faults = False
        self.force_defect = False
        self.survey = None
        self.survey_count = 0
        self.drone = {"x": DRONE_HOME[0], "z": DRONE_HOME[1], "alt": 0.0, "state": "idle", "task": None, "scan": 0.0}
        self.machines = {}
        for ident, kind, x, z in FLEET:
            self.machines[ident] = {"id": ident, "type": kind, "x": x, "z": z, "yaw": 0.0,
                                    "fault": 0.0, "fault_kind": "", "task": None, "home": (x, z), "blocked_by": "",
                                    "speed_mps": 0.0, "distance_m": 0.0}
        self.workers = [{"id": "HW-{}".format(i + 1), "type": "worker", "x": -30.0 + 3 * i,
                         "z": -30.0, "home": (-30.0 + 3 * i, -30.0), "state": "idle",
                         "machine": None, "repair": 0.0, "blocked_by": "", "yaw": 0.0, "fault": 0.0,
                         "goal": None}
                        for i in range(5)]
        self.tasks = []
        for site in self.sites:
            self._add_tasks(site)

    def _add_tasks(self, site):
        x, z = site["x"], site["z"]
        hx, hz = site["width"] / 2.0, site["length"] / 2.0
        area = site["width"] * site["length"] / 96.0
        height = site["height"] / 2.4
        offset = TRAVEL_RADIUS["wall_placer"] + CLEARANCE + 0.5
        definitions = [
            ("exc-west", "Excavate W", "excavate", [], (x - hx / 2, z), 14 * area),
            ("exc-east", "Excavate E", "excavate", [], (x + hx / 2, z), 14 * area),
            ("grade-west", "Grade W", "grade", ["exc-west", "exc-east"], (x - hx / 2, z), 10 * area),
            ("grade-east", "Grade E", "grade", ["exc-west", "exc-east"], (x + hx / 2, z), 10 * area),
            ("compact", "Compact", "compact", ["grade-west", "grade-east"], (x, z), 14 * area),
            ("signoff", "Sign-off", "approve", ["compact"], (x, z), 0),
            ("wall-north", "Wall N", "wall", ["signoff"], (x, z + hz + offset), 9 * site["width"] / 12 * height),
            ("wall-south", "Wall S", "wall", ["signoff"], (x, z - hz - offset), 9 * site["width"] / 12 * height),
            ("wall-east", "Wall E", "wall", ["signoff"], (x + hx + offset, z), 9 * site["length"] / 8 * height),
            ("wall-west", "Wall W", "wall", ["signoff"], (x - hx - offset, z), 9 * site["length"] / 8 * height),
        ]
        for part, name, kind, deps, point, duration in definitions:
            point = rotate_point(site, *point)
            ident = site["id"] + "/" + part
            self.tasks.append({"id": ident, "site": site["id"], "part": part,
                               "name": site["id"] + " " + name, "kind": kind,
                               "deps": [site["id"] + "/" + dep for dep in deps],
                               "x": point[0], "z": point[1], "duration": duration,
                               "progress": 0.0, "status": "pending", "machine": None, "note": "", "attempts": 0,
                               "finished": 0.0, "start": -1.0, "end": -1.0, "review": None})

    # ----- helpers -----
    def _task(self, ident):
        return next(t for t in self.tasks if t["id"] == ident)

    def _site(self, ident):
        return next(s for s in self.sites if s["id"] == ident)

    def _region(self, task):
        site = self._site(task["site"])
        x, z = site["x"], site["z"]
        hx, hz = site["width"] / 2, site["length"] / 2
        part = task["part"]
        if part.endswith("west") and task["kind"] in ("excavate", "grade"):
            return x - hx, z - hz, x, z + hz
        if part.endswith("east") and task["kind"] in ("excavate", "grade"):
            return x, z - hz, x + hx, z + hz
        if part == "wall-north":
            return x - hx, z + hz - 0.5, x + hx, z + hz + 0.5
        if part == "wall-south":
            return x - hx, z - hz - 0.5, x + hx, z - hz + 0.5
        if part == "wall-east":
            return x + hx - 0.5, z - hz, x + hx + 0.5, z + hz
        if part == "wall-west":
            return x - hx - 0.5, z - hz, x - hx + 0.5, z + hz
        return x - hx, z - hz, x + hx, z + hz

    @staticmethod
    def _eff(machine):
        return max(0.25, 1.0 - 0.6 * machine["fault"])

    @staticmethod
    def _broken(machine):
        return machine["fault"] >= BREAKDOWN_SEVERITY

    def _log(self, text):
        self.events.append("{:5.1f}s  {}".format(self.elapsed, text))
        del self.events[:-EVENT_LIMIT]

    def _blockers(self, task):
        """Machines that must leave the pad before compaction or wall placement can begin."""
        if task["kind"] not in ("compact", "wall"):
            return []
        site = self._site(task["site"])
        blockers = []
        for m in list(self.machines.values()) + self.workers:
            x, z = rotate_point(site, m["x"], m["z"], inverse=True)
            if (abs(x - site["x"]) < site["width"] / 2 + self._radius(m) + CLEARANCE
                    and abs(z - site["z"]) < site["length"] / 2 + self._radius(m) + CLEARANCE):
                blockers.append(m["id"])
        return blockers

    def _complete(self):
        return bool(self.tasks) and all(t["status"] == "done" for t in self.tasks)

    def _radius(self, machine):
        if machine["type"] == "worker":
            return WORKER_RADIUS
        task = self._task(machine["task"]) if machine["task"] else None
        if task and task["status"] in ("running", "inspect", "inspecting"):
            return self._work_radius(task)
        return TRAVEL_RADIUS[machine["type"]]

    def _work_radius(self, task):
        if task["kind"] != "wall":
            return WORK_RADIUS[KIND_TO_TYPE[task["kind"]]]
        site = self._site(task["site"])
        length = site["width"] if task["part"] in ("wall-north", "wall-south") else site["length"]
        return self._wall_radius(length)

    @staticmethod
    def _wall_radius(length):
        offset = TRAVEL_RADIUS["wall_placer"] + CLEARANCE + 0.5
        return max(WORK_RADIUS["wall_placer"], math.hypot(length / 2.0, offset) + 2.0)

    def _work_blockers(self, machine):
        radius = self._work_radius(self._task(machine["task"]))
        return [other["id"] for other in list(self.machines.values()) + self.workers if other is not machine
                and math.hypot(machine["x"] - other["x"], machine["z"] - other["z"])
                < radius + self._radius(other) + CLEARANCE]

    # ----- public API -----
    def state(self):
        with self.lock:
            self._advance(self.clock())
            return self._snapshot()

    def _validate_plan(self, data):
        if not isinstance(data, dict):
            raise ValueError("Expected a JSON object")
        if len(self.sites) >= MAX_SITES:
            raise ValueError("At most {} sites can be planned".format(MAX_SITES))
        values = {}
        for key in ("x", "z", "width", "length", "height"):
            value = data.get(key)
            if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
                raise ValueError("{} must be a finite number".format(key))
            values[key] = float(value)
        rotation = data.get("rotation", 0.0)
        if isinstance(rotation, bool) or not isinstance(rotation, (int, float)) or not math.isfinite(rotation):
            raise ValueError("rotation must be a finite number")
        if abs(rotation / 15 - round(rotation / 15)) > 1e-8:
            raise ValueError("rotation must be in 15-degree increments")
        values["rotation"] = float(rotation % 360)
        x, z, width, length, height = (values[k] for k in ("x", "z", "width", "length", "height"))
        if not (MIN_DIMENSION <= width <= MAX_DIMENSION and MIN_DIMENSION <= length <= MAX_DIMENSION
                and MIN_HEIGHT <= height <= MAX_HEIGHT):
            raise ValueError("Width and length must be 8-36 m and wall height 2-10 m")
        angle = math.radians(values["rotation"])
        bound_x = abs(math.cos(angle)) * width / 2 + abs(math.sin(angle)) * length / 2
        bound_z = abs(math.sin(angle)) * width / 2 + abs(math.cos(angle)) * length / 2
        if abs(x) + bound_x > FIELD_HALF or abs(z) + bound_z > FIELD_HALF:
            raise ValueError("Building must fit within the marked 180 m field")
        if any(rectangles_overlap(values, s, 8.0) for s in self.sites):
            raise ValueError("Leave at least 16 m between building footprints")
        for machine in self.machines.values():
            mx, mz = rotate_point(values, *machine["home"], inverse=True)
            if abs(x - mx) < width / 2 + 15.0 and abs(z - mz) < length / 2 + 15.0:
                raise ValueError("Leave 15 m between the building and fleet staging")
        offset = TRAVEL_RADIUS["wall_placer"] + CLEARANCE + 0.5
        wall_positions = ((x, z + length / 2 + offset, width),
                          (x, z - length / 2 - offset, width),
                          (x + width / 2 + offset, z, length),
                          (x - width / 2 - offset, z, length))
        wall_positions = [(*rotate_point(values, wx, wz), side) for wx, wz, side in wall_positions]
        if any(math.hypot(wx - machine["home"][0], wz - machine["home"][1])
               < self._wall_radius(side) + TRAVEL_RADIUS[machine["type"]] + CLEARANCE
               for wx, wz, side in wall_positions for machine in self.machines.values()):
            raise ValueError("Wall work area is too close to fleet staging")
        return values

    def validate_plan(self, data):
        with self.lock:
            self._validate_plan(data)
            return {"valid": True}

    def plan(self, data):
        if not isinstance(data, dict) or data.get("action") not in ("add", "remove", "clear"):
            raise ValueError("Expected plan action: add, remove or clear")
        with self.lock:
            self._advance(self.clock())
            action = data["action"]
            if action != "add" and (self.running or self.elapsed > 0):
                raise ValueError("Reset the job before removing plans")
            if action == "clear":
                self.sites.clear()
                self.next_site = 1
                self.reset_locked()
            elif action == "remove":
                site_id = data.get("site")
                if not any(s["id"] == site_id for s in self.sites):
                    raise ValueError("Unknown building site")
                self.sites = [s for s in self.sites if s["id"] != site_id]
                self.reset_locked()
            else:
                values = self._validate_plan(data)
                site = dict(values, id="S{}".format(self.next_site))
                self.next_site += 1
                self.sites.append(site)
                self._add_tasks(site)
                self._log("{} added to plan".format(site["id"]))
                self._schedule()
            return self._snapshot()

    def job(self, data):
        action = data.get("action") if isinstance(data, dict) else None
        if action not in ("start", "reset", "approve", "defect", "speed", "random_faults"):
            raise ValueError("Expected job action: start, reset, approve, defect, speed or random_faults")
        if action == "speed" and (type(data.get("speed")) is not int or data["speed"] not in (1, FAST_FORWARD)):
            raise ValueError("Speed must be 1 or {}".format(FAST_FORWARD))
        if action == "random_faults" and type(data.get("enabled")) is not bool:
            raise ValueError("enabled must be a boolean")
        with self.lock:
            self._advance(self.clock())
            if action == "reset":
                self.reset_locked()
            elif action == "random_faults":
                self.random_faults = data["enabled"]
                self._log("Random faults {}".format("enabled" if self.random_faults else "disabled"))
            elif action == "speed":
                self.speed = data["speed"]
                self._log("Simulation speed set to {}x".format(self.speed))
            elif action == "defect":
                self.force_defect = True
                self._log("Test: next inspection will find a defect")
            elif action == "approve":
                site_id = data.get("site")
                matches = [t for t in self.tasks if t["part"] == "signoff" and t["status"] == "ready"
                           and (site_id is None or t["site"] == site_id)]
                if len(matches) != 1:
                    raise ValueError("Select one site waiting for approval")
                task = matches[0]
                task["status"] = "done"
                task["end"] = self.elapsed
                self._log("Supervisor approved {} foundation".format(task["site"]))
                self._schedule()
            elif not self.running and not self._complete():
                if not self.sites:
                    raise ValueError("Plan at least one building before starting")
                self.running = True
                self.last = self.clock()
                self._log("Job started")
            return self._snapshot()

    def fault(self, data):
        if not isinstance(data, dict):
            raise ValueError("Expected a JSON object")
        ident = data.get("machine")
        severity = data.get("severity")
        kind = data.get("kind", "mechanical")
        if ident not in self.machines:
            raise ValueError("Unknown machine")
        if isinstance(severity, bool) or not isinstance(severity, (int, float)) \
                or not math.isfinite(severity) or not 0 <= severity <= 1:
            raise ValueError("severity must be between 0 and 1")
        if kind not in ("mechanical", "comms"):
            raise ValueError("kind must be mechanical or comms")
        with self.lock:
            self._advance(self.clock())
            machine = self.machines[ident]
            was_broken = self._broken(machine)
            machine["fault"] = float(severity)
            machine["fault_kind"] = kind if severity > 0 else ""
            if severity > 0:
                machine["speed_mps"] = 0.0
                machine["blocked_by"] = "awaiting repair"
            if self._broken(machine) and not was_broken:
                self._log("{} BREAKDOWN".format(ident))
            elif was_broken and not self._broken(machine):
                self._log("{} recovered".format(ident))
            elif severity > 0:
                self._log("{} degraded to {:.0f}%".format(ident, 100 * (1 - self._eff(machine))))
            self._schedule()
            return self._snapshot()

    # ----- simulation -----
    def _advance(self, now):
        elapsed = max(0.0, min(now - self.last, 0.5)) * self.speed
        self.last = now
        while elapsed > 1e-9:
            dt = min(elapsed, MAX_SIM_STEP)
            self._step(dt)
            elapsed -= dt

    def _step(self, dt):
        parking = any(m["task"] is None and math.hypot(
            m["x"] - m["home"][0], m["z"] - m["home"][1]) > ARRIVE_DISTANCE for m in self.machines.values())
        busy_drone = self.drone["state"] != "idle" or self.drone["alt"] > 0.0 or any(
            t["status"] in ("inspect", "inspecting") for t in self.tasks)
        busy_workers = any(w["state"] != "idle" for w in self.workers) or any(
            m["fault"] > 0 for m in self.machines.values())
        if not (self.running or parking or busy_drone or busy_workers):
            for machine in self.machines.values():
                machine["speed_mps"] = 0.0
            return
        if self.running:
            self.elapsed += dt
            if self.random_faults:
                for machine in self.machines.values():
                    if machine["fault"] == 0 and self.fault_rng.random() < 1 - math.exp(-RANDOM_FAULT_RATE * dt):
                        machine["fault"] = 1.0
                        machine["fault_kind"] = self.fault_rng.choice(("mechanical", "comms"))
                        self._log("{} random {} fault".format(machine["id"], machine["fault_kind"]))
        self._schedule()
        self._dispatch_workers()
        for machine in self.machines.values():
            old_x, old_z = machine["x"], machine["z"]
            self._step_machine(machine, dt)
            distance = math.hypot(machine["x"] - old_x, machine["z"] - old_z)
            machine["speed_mps"] = distance / dt
            machine["distance_m"] += distance
        for worker in self.workers:
            self._step_worker(worker, dt)
        self._step_drone(dt)
        self._schedule()
        if self._complete() and self.running:
            self.running = False
            self._log("Job complete in {:.0f}s".format(self.elapsed))

    def _dispatch_workers(self):
        assigned = {w["machine"] for w in self.workers if w["state"] in ("travelling", "repairing")}
        for machine in self.machines.values():
            if machine["fault"] <= 0 or machine["id"] in assigned:
                continue
            available = [w for w in self.workers if w["state"] == "idle"]
            if not available:
                continue
            worker = min(available, key=lambda w: math.hypot(w["x"] - machine["x"], w["z"] - machine["z"]))
            worker.update(state="travelling", machine=machine["id"], repair=0.0, goal=None)
            self._log("{} dispatched to {}".format(worker["id"], machine["id"]))

    def _step_worker(self, worker, dt):
        if worker["state"] == "idle":
            return
        if worker["state"] == "returning":
            if not self._move(worker, worker["home"], dt):
                worker.update(state="idle", machine=None, repair=0.0)
            return
        machine = self.machines[worker["machine"]]
        if machine["fault"] <= 0:
            worker.update(state="returning", machine=None, repair=0.0)
            return
        stand_off = self._radius(machine) + WORKER_RADIUS + CLEARANCE + 0.3
        goal = worker["goal"]
        if goal is None or abs(math.dist(goal, (machine["x"], machine["z"])) - stand_off) > 0.01:
            angle = math.atan2(worker["z"] - machine["z"], worker["x"] - machine["x"])
            goal = None
            for i in range(ROUTE_SAMPLES):
                turn = ((i + 1) // 2) * (1 if i % 2 else -1) * 2 * math.pi / ROUTE_SAMPLES
                candidate = (machine["x"] + math.cos(angle + turn) * stand_off,
                             machine["z"] + math.sin(angle + turn) * stand_off)
                waypoint, _ = self._route(worker, candidate)
                if waypoint is not None:
                    goal = candidate
                    break
            if goal is None:
                worker["blocked_by"] = "repair access obstructed"
                return
            worker["goal"] = goal
        if math.dist((worker["x"], worker["z"]), goal) > ARRIVE_DISTANCE:
            worker["state"] = "travelling"
            self._move(worker, goal, dt)
            if worker["blocked_by"]:
                worker["goal"] = None
            return
        worker["blocked_by"] = ""
        worker["state"] = "repairing"
        worker["repair"] = min(1.0, worker["repair"] + dt / REPAIR_SECONDS)
        if worker["repair"] >= 1:
            machine["fault"] = 0.0
            machine["fault_kind"] = ""
            self._log("{} repaired {}".format(worker["id"], machine["id"]))
            worker.update(state="returning", machine=None)

    def _schedule(self):
        # Stop and release active work on any machine fault, keeping its progress.
        for task in self.tasks:
            if task["status"] in ("assigned", "running") and self.machines[task["machine"]]["fault"] > 0:
                old = task["machine"]
                self.machines[old]["task"] = None
                task["machine"] = None
                task["status"] = "ready"
                self.reassignments += 1
                self._log("{} released {} at {:.0f}%".format(old, task["name"], 100 * task["progress"]))
        for task in self.tasks:
            if task["status"] == "pending" and all(self._task(d)["status"] == "done" for d in task["deps"]):
                task["status"] = "ready"
                if task["kind"] == "approve":
                    task["start"] = self.elapsed
                    task["note"] = "awaiting supervisor approval"
                    self._log("Foundation verified: awaiting supervisor sign-off")
        if not self.running:
            return
        for task in self.tasks:
            if task["status"] != "ready" or task["kind"] == "approve":
                continue
            blockers = self._blockers(task)
            task["note"] = "pad not clear: " + ", ".join(blockers) if blockers else ""
            if blockers:
                continue
            work_radius = self._work_radius(task)
            reserved = [other["id"] for other in self.tasks
                        if other["status"] in ("assigned", "running", "inspect", "inspecting")
                        and math.hypot(task["x"] - other["x"], task["z"] - other["z"])
                        < work_radius + self._work_radius(other) + CLEARANCE]
            if reserved:
                task["note"] = "work zone reserved: " + ", ".join(reserved)
                continue
            candidates = [m for m in self.machines.values()
                          if m["type"] == KIND_TO_TYPE[task["kind"]] and m["task"] is None and m["fault"] == 0]
            if not candidates:
                continue
            best = min(candidates, key=lambda m: math.hypot(m["x"] - task["x"], m["z"] - task["z"]) / self._eff(m))
            best["task"] = task["id"]
            task["machine"] = best["id"]
            task["status"] = "assigned"
            if task["start"] < 0:
                task["start"] = self.elapsed
            self._log("{} -> {}".format(best["id"], task["name"]))

    def _step_machine(self, machine, dt):
        if machine["fault"] > 0:
            machine["blocked_by"] = "awaiting repair"
            return
        if machine["task"] is None:
            self._move(machine, machine["home"], dt)
            return
        task = self._task(machine["task"])
        if task["status"] in ("inspect", "inspecting"):
            return
        if self._move(machine, (task["x"], task["z"]), dt):
            return
        blockers = self._work_blockers(machine)
        if blockers:
            machine["blocked_by"] = ", ".join(blockers)
            task["status"] = "assigned"
            task["note"] = "work zone occupied: " + machine["blocked_by"]
            return
        machine["blocked_by"] = ""
        task["note"] = ""
        task["status"] = "running"
        duration = task["duration"] * (REWORK_FRACTION if task["attempts"] else 1.0)
        task["progress"] = min(1.0, task["progress"] + dt / duration * self._eff(machine))
        if task["progress"] >= 1.0 - 1e-9:
            task["progress"] = 1.0
            task["status"] = "inspect"
            task["finished"] = self.elapsed
            self._log("{} finished {}: drone inspection queued".format(machine["id"], task["name"]))

    def _step_drone(self, dt):
        drone = self.drone
        if drone["state"] == "idle" or drone["task"] is None:
            queue = sorted((t for t in self.tasks if t["status"] == "inspect"), key=lambda t: t["finished"])
            if queue and self.running:
                queue[0]["status"] = "inspecting"
                drone["task"] = queue[0]["id"]
                drone["state"] = "flying"
                drone["scan"] = 0.0
                self._log("DR-1 launched to inspect {}".format(queue[0]["name"]))
            else:
                drone["state"] = "idle"
                self._fly(DRONE_HOME, 0.0, dt)
                return
        x0, z0, x1, z1 = self._region(self._task(drone["task"]))
        if drone["state"] == "flying":
            site = self._site(self._task(drone["task"])["site"])
            center = rotate_point(site, (x0 + x1) / 2.0, (z0 + z1) / 2.0)
            arrived = not self._fly(center, DRONE_ALTITUDE, dt)
            if arrived:
                drone["state"] = "scanning"
        elif drone["state"] == "scanning":
            drone["scan"] += dt / SCAN_SECONDS
            if drone["scan"] >= 1.0:
                self._finish_inspection(self._task(drone["task"]))
                drone["task"] = None
                drone["state"] = "idle"
                drone["scan"] = 0.0

    def _fly(self, point, altitude, dt):
        """Moves the drone toward a point and altitude; returns True while still en route."""
        drone = self.drone
        dx, dz = point[0] - drone["x"], point[1] - drone["z"]
        distance = math.hypot(dx, dz)
        step = min(distance, DRONE_SPEED * dt)
        if distance > 1e-6:
            drone["x"] += dx / distance * step
            drone["z"] += dz / distance * step
        climb = min(abs(altitude - drone["alt"]), 6.0 * dt)
        drone["alt"] += climb if altitude > drone["alt"] else -climb
        return distance > 0.3 or abs(altitude - drone["alt"]) > 0.05

    def _finish_inspection(self, task):
        machine = self.machines[task["machine"]]
        survey = self._as_built(task, machine)
        self.survey = survey
        task["review"] = {key: value for key, value in survey.items() if key != "cells"}
        passed = survey["verdict"] == "PASS"
        self._log("DR-1: {} {:.0f}% in tolerance - {}".format(task["name"], 100 * survey["within"], survey["verdict"]))
        if passed:
            task["status"] = "done"
            task["end"] = self.elapsed
            machine["task"] = None
        else:
            task["attempts"] += 1
            task["progress"] = 0.0
            task["status"] = "assigned"
            self._log("{} reworking {}".format(machine["id"], task["name"]))

    def _as_built(self, task, machine):
        sigma, tolerance, patch_offset, unit = QUALITY[task["kind"]]
        sigma *= 1.0 + 3.0 * machine["fault"]
        if task["attempts"]:
            sigma *= 0.6
        forced = self.force_defect
        defect = forced or (task["attempts"] == 0 and self.rng.random() < DEFECT_CHANCE)
        self.force_defect = False
        x0, z0, x1, z1 = self._region(task)
        site = self._site(task["site"])
        cols = math.ceil(site["width"] / CELL)
        rows = math.ceil(site["length"] / CELL)
        self.survey_count += 1
        survey = {"id": self.survey_count, "task": task["id"], "name": task["name"], "attempt": task["attempts"] + 1,
                  "site": site["id"], "unit": unit, "tolerance": tolerance, "cols": 0, "rows": 0, "cells": [], "within": 1.0,
                  "verdict": "PASS", "defect": defect, "machine": machine.get("id", ""),
                  "sample_time": self.elapsed}
        if task["kind"] == "wall":
            value = self.rng.gauss(0.0, sigma) + (patch_offset if defect else 0.0)
            if forced and abs(value) <= tolerance:
                value = tolerance + patch_offset
            survey["within"] = 1.0 if abs(value) <= tolerance else 0.0
            survey.update(samples=1, in_tolerance=int(survey["within"]), mean_abs=abs(value), max_abs=abs(value))
            survey["verdict"] = "PASS" if survey["within"] >= PASS_FRACTION else "FAIL"
            return survey
        patch_width, patch_depth = (x1 - x0) * 0.4, (z1 - z0) * 0.4
        patch = (self.rng.uniform(x0 + patch_width / 2, x1 - patch_width / 2),
                 self.rng.uniform(z0 + patch_depth / 2, z1 - patch_depth / 2))
        cells, inside, good, total_abs, max_abs = [], 0, 0, 0.0, 0.0
        for j in range(rows):
            for i in range(cols):
                x = site["x"] - site["width"] / 2 + (i + 0.5) * site["width"] / cols
                z = site["z"] - site["length"] / 2 + (j + 0.5) * site["length"] / rows
                if not (x0 <= x <= x1 and z0 <= z <= z1):
                    cells.append(-9999)
                    continue
                value = self.rng.gauss(0.0, sigma)
                in_patch = defect and abs(x - patch[0]) <= patch_width / 2 and abs(z - patch[1]) <= patch_depth / 2
                if in_patch:
                    value += patch_offset
                if task["kind"] == "compact":
                    value = max(0.0, value - 10.0)
                if forced and in_patch and abs(value) <= tolerance:
                    value = tolerance + patch_offset
                inside += 1
                good += abs(value) <= tolerance
                total_abs += abs(value)
                max_abs = max(max_abs, abs(value))
                cells.append(int(round(value)))
        survey.update(cols=cols, rows=rows, cells=cells, within=good / inside, samples=inside,
                      in_tolerance=good, mean_abs=total_abs / inside, max_abs=max_abs)
        survey["verdict"] = "PASS" if survey["within"] >= PASS_FRACTION else "FAIL"
        return survey

    @staticmethod
    def _segment_clear(a, b, obstacles, buildings=()):
        dx, dz = b[0] - a[0], b[1] - a[1]
        length_sq = dx * dx + dz * dz
        for x, z, radius, _ in obstacles:
            t = max(0.0, min(1.0, ((x - a[0]) * dx + (z - a[1]) * dz) / length_sq)) if length_sq else 0.0
            if math.hypot(a[0] + t * dx - x, a[1] + t * dz - z) < radius - 1e-8:
                return False
        for x0, z0, x1, z1, _, rotation in buildings:
            site = {"x": (x0 + x1) / 2, "z": (z0 + z1) / 2, "rotation": rotation}
            aa = rotate_point(site, *a, inverse=True)
            bb = rotate_point(site, *b, inverse=True)
            bdx, bdz = bb[0] - aa[0], bb[1] - aa[1]
            low, high = 0.0, 1.0
            for origin, delta, minimum, maximum in ((aa[0], bdx, x0, x1), (aa[1], bdz, z0, z1)):
                if abs(delta) < 1e-9:
                    if origin <= minimum or origin >= maximum:
                        break
                else:
                    t0, t1 = (minimum - origin) / delta, (maximum - origin) / delta
                    low, high = max(low, min(t0, t1)), min(high, max(t0, t1))
                    if low >= high:
                        break
            else:
                if low < high:
                    return False
        return True

    def _route(self, machine, point):
        start = (machine["x"], machine["z"])
        obstacles = [(other["x"], other["z"],
                      TRAVEL_RADIUS[machine["type"]] + self._radius(other) + CLEARANCE, other["id"])
                     for other in list(self.machines.values()) + self.workers if other is not machine]
        radius = TRAVEL_RADIUS[machine["type"]] + CLEARANCE
        buildings = [(s["x"] - s["width"] / 2 - radius, s["z"] - s["length"] / 2 - radius,
                      s["x"] + s["width"] / 2 + radius, s["z"] + s["length"] / 2 + radius,
                      s["id"], s.get("rotation", 0.0))
                     for s in self.sites if any(t["site"] == s["id"] and t["kind"] == "wall"
                         and (t["progress"] > 0 or t["attempts"] > 0 or t["status"] in
                              ("assigned", "running", "inspect", "inspecting", "done")) for t in self.tasks)]
        if self._segment_clear(start, point, obstacles, buildings):
            return point, ""
        blocking_goal = [ident for x, z, radius, ident in obstacles
                         if math.hypot(point[0] - x, point[1] - z) < radius]
        blocking_goal += [ident for x0, z0, x1, z1, ident, angle in buildings
                          if not self._segment_clear(point, point, [], [(x0, z0, x1, z1, ident, angle)])]
        if blocking_goal:
            return None, ", ".join(blocking_goal)

        nodes = [start, point]
        for x, z, radius, _ in obstacles:
            ring = (radius + 0.05) / math.cos(math.pi / ROUTE_SAMPLES)
            for i in range(ROUTE_SAMPLES):
                angle = 2.0 * math.pi * i / ROUTE_SAMPLES
                node = (x + ring * math.cos(angle), z + ring * math.sin(angle))
                if self._segment_clear(node, node, obstacles, buildings):
                    nodes.append(node)
        for x0, z0, x1, z1, _, angle in buildings:
            for x in (x0 - 0.05, x1 + 0.05):
                for z in (z0 - 0.05, z1 + 0.05):
                    node = rotate_point({"x": (x0 + x1) / 2, "z": (z0 + z1) / 2, "rotation": angle}, x, z)
                    if self._segment_clear(node, node, obstacles, buildings):
                        nodes.append(node)
        queue = [(math.dist(start, point), 0.0, 0)]
        costs = {0: 0.0}
        previous = {}
        while queue:
            _, cost, index = heapq.heappop(queue)
            if cost > costs[index] + 1e-9:
                continue
            if index == 1:
                while previous[index] != 0:
                    index = previous[index]
                return nodes[index], ""
            for nxt in range(1, len(nodes)):
                if nxt == index or not self._segment_clear(nodes[index], nodes[nxt], obstacles, buildings):
                    continue
                new_cost = cost + math.dist(nodes[index], nodes[nxt])
                if new_cost + 1e-9 < costs.get(nxt, math.inf):
                    costs[nxt] = new_cost
                    previous[nxt] = index
                    heapq.heappush(queue, (new_cost + math.dist(nodes[nxt], point), new_cost, nxt))
        return None, "route obstructed"

    def _move(self, machine, point, dt, speed_scale=1.0):
        """Drive along a collision-checked path; return True until the destination is reached."""
        dx, dz = point[0] - machine["x"], point[1] - machine["z"]
        distance = math.hypot(dx, dz)
        if distance <= ARRIVE_DISTANCE:
            machine["blocked_by"] = ""
            return False
        waypoint, blocked = self._route(machine, point)
        machine["blocked_by"] = blocked
        if waypoint is None:
            return True
        dx, dz = waypoint[0] - machine["x"], waypoint[1] - machine["z"]
        distance = math.hypot(dx, dz)
        if distance < 1e-8:
            machine["blocked_by"] = "route obstructed"
            return True
        machine["yaw"] = math.degrees(math.atan2(dx, dz)) % 360.0
        speed = MACHINE_TYPES[machine["type"]][1] * self._eff(machine) * speed_scale
        step = min(distance, speed * dt)
        machine["x"] += dx / distance * step
        machine["z"] += dz / distance * step
        return True

    def _machine_status(self, machine):
        if self._broken(machine):
            return "broken"
        if machine["fault"] > 0:
            return "faulted"
        if machine["blocked_by"]:
            return "blocked"
        if machine["task"] is None:
            home = machine["home"]
            return "returning" if math.hypot(machine["x"] - home[0], machine["z"] - home[1]) > ARRIVE_DISTANCE else "idle"
        status = self._task(machine["task"])["status"]
        if status in ("inspect", "inspecting"):
            return "waiting"
        return "working" if status == "running" else "travelling"

    def _telemetry(self, machine):
        status = self._machine_status(machine)
        task = self._task(machine["task"]) if machine["task"] else None
        moving = machine["speed_mps"] > 0.01 and status != "broken"
        working = status == "working"
        return {
            "sample_time": self.elapsed,
            "speed_mps": machine["speed_mps"],
            "distance_m": machine["distance_m"],
            "drive_load_pct": min(100.0, 40.0 + 60.0 * machine["fault"]) if moving else 0.0,
            "work_load_pct": min(100.0, 55.0 + 45.0 * machine["fault"]) if working else 0.0,
            "clearance_radius_m": self._radius(machine),
            "task_progress": task["progress"] if task else 0.0,
            "task_status": task["status"] if task else "",
        }

    def _drone_snapshot(self):
        drone = self.drone
        away = math.hypot(drone["x"] - DRONE_HOME[0], drone["z"] - DRONE_HOME[1]) > ARRIVE_DISTANCE or drone["alt"] > 0.05
        footprint = self._region(self._task(drone["task"])) if drone["task"] else (0.0, 0.0, 0.0, 0.0)
        return {"x": drone["x"], "z": drone["z"], "alt": drone["alt"], "scan": drone["scan"],
                "state": "returning" if drone["state"] == "idle" and away else drone["state"],
                "task": drone["task"] or "", "x0": footprint[0], "z0": footprint[1],
                "x1": footprint[2], "z1": footprint[3]}

    def _snapshot(self):
        self.revision += 1
        done = sum(1 for t in self.tasks if t["status"] == "done")
        return {
            "session": self.session, "revision": self.revision, "schema": 2,
            "running": self.running, "complete": self._complete(), "elapsed": self.elapsed, "speed": self.speed,
            "random_faults": self.random_faults,
            "done": done, "total": len(self.tasks), "reassignments": self.reassignments,
            "sites": [dict(s) for s in self.sites],
            "events": list(self.events),
            "workers": [dict(w, home=None, machine=w["machine"] or "") for w in self.workers],
            "machines": [dict(m, home=None, task=m["task"] or "", status=self._machine_status(m), eff=self._eff(m),
                              telemetry=self._telemetry(m), label=MACHINE_TYPES[m["type"]][0]) for m in self.machines.values()],
            "tasks": [dict(t, machine=t["machine"] or "",
                           shown=1.0 if t["attempts"] or t["status"] in ("inspect", "inspecting", "done") else t["progress"])
                      for t in self.tasks],
            "drone": self._drone_snapshot(),
            "survey": self.survey or {"id": 0, "task": "", "site": "", "name": "", "attempt": 0, "unit": "", "tolerance": 0.0,
                                      "cols": 0, "rows": 0, "cells": [], "within": 1.0, "verdict": "", "defect": False},
        }
