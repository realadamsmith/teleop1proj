"""Simulation-only multi-machine construction scheduler.

A building-pad job is a dependency graph (excavate -> grade -> compact -> sign-off -> cast-in-place walls).
The scheduler assigns each ready task to the nearest healthy machine of the right type and
reassigns work, keeping its progress, when a machine faults. Simulated workers repair
stopped machines. Surface surveys and rover checks review earthwork geometry;
roller coverage and technician spot tests gate compaction acceptance.
Failed steps are reworked and a supervisor signs off the simulated earthwork handoff.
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
PAD_ELEVATION = -0.9
COMPACTION_PASSES = 3
DENSITY_TARGET = 95.0
# Demo acceptance profile, not a universal specification or a laboratory calibration.
LAB_MAX_DRY_DENSITY = 2000.0
OPTIMUM_MOISTURE = 12.0
MOISTURE_TOLERANCE = 2.0
FIELD_TEST_SECONDS = 2.0
CONCRETE_SECTIONS = 4
CONCRETE_THICKNESS = 0.3
CONCRETE_CURE_SECONDS = 20.0
MANUAL_TIMEOUT = 0.35
DAY_MINUTES = 24 * 60
SHIFT_START, SHIFT_END = 7 * 60, 19 * 60
FIELD_HALF = 90.0
MAX_SITES = 15
MIN_DIMENSION, MAX_DIMENSION = 8.0, 36.0
MIN_HEIGHT, MAX_HEIGHT = 2.0, 10.0
DRONE_HOME = (16.0, -13.0)
DRONE_ROLES = {
    "DR-1": ("TOPO SURVEY", "simulated LiDAR + RGB", "excavate", DRONE_HOME),
    "DR-2": ("GRADE CHECK", "simulated RGB + RTK checkpoints", "grade", (20.0, -13.0)),
}
LIGHT_DEPLOY_SECONDS = 8.0
LIGHT_POSITIONS = ((-94.0, -65.0), (94.0, -65.0), (-94.0, 65.0), (94.0, 65.0))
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
TRAVEL_RADIUS = {"excavator": 2.5, "dozer": 3.1, "roller": 2.8, "concrete_pump": 2.6, "worker": 0.5}
WORKER_RADIUS = 0.5
WORKER_SPEED = 1.68
REPAIR_SECONDS = 20.0
RANDOM_FAULT_RATE = 1.0 / 600.0
WORK_RADIUS = {"excavator": 6.9, "dozer": 3.1, "roller": 2.8, "concrete_pump": 8.0}

# kind: (noise sigma, tolerance, defect offset, unit); heights in mm, compaction shortfall in 0.1 % density
QUALITY = {
    "excavate": (60.0, 150.0, 300.0, "mm"),
    "grade": (20.0, 50.0, 120.0, "mm"),
    "compact": (6.0, 5.0, 60.0, "0.1%"),
}
# type: (label, travel speed m/s)
MACHINE_TYPES = {
    "excavator": ("EXCAVATOR", 2.4),
    "dozer": ("DOZER", 3.0),
    "roller": ("ROLLER", 2.4),
    "concrete_pump": ("CONCRETE PUMP", 2.16),
    "worker": ("WORKER", WORKER_SPEED),
}
KIND_TO_TYPE = {"excavate": "excavator", "grade": "dozer", "compact": "roller", "wall": "concrete_pump"}

FLEET = [
    ("EX-1", "excavator", -18.0, -20.0),
    ("EX-2", "excavator", -12.0, -20.0),
    ("DZ-1", "dozer", -6.0, -20.0),
    ("RL-1", "roller", 0.5, -20.0),
    ("CP-1", "concrete_pump", 6.5, -20.0),
    ("CP-2", "concrete_pump", 12.5, -20.0),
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
        self.clock_origin = self.clock()
        self.clock_offset = 0.0
        self.reset_locked()

    def _clock_minutes(self, now):
        return (SHIFT_START + now - self.clock_origin + self.clock_offset) % DAY_MINUTES

    def _on_shift(self, now):
        return SHIFT_START <= self._clock_minutes(now) < SHIFT_END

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
        self.manual = None
        self.drones = {ident: {"id": ident, "type": "drone", "x": home[0], "z": home[1],
                              "alt": 0.0, "yaw": 0.0, "gimbal": -60.0,
                              "state": "idle", "task": None, "scan": 0.0}
                       for ident, (_, _, _, home) in DRONE_ROLES.items()}
        self.drone = self.drones["DR-1"]
        self.lights = [{"id": "LT-{}".format(i + 1), "x": x, "z": z, "height": 18.0,
                        "progress": 0.0, "worker": "", "status": "pending"} for i, (x, z) in enumerate(LIGHT_POSITIONS)]
        self.machines = {}
        for ident, kind, x, z in FLEET:
            self.machines[ident] = {"id": ident, "type": kind, "x": x, "z": z, "yaw": 0.0,
                                    "fault": 0.0, "fault_kind": "", "task": None, "home": (x, z), "blocked_by": "",
                                    "speed_mps": 0.0, "distance_m": 0.0,
                                    "tool": {"boom": 35.0, "stick": 80.0, "curl": 0.0, "slew": 0.0,
                                             "blade": 0.8, "hoist": 2.0, "extension": 3.0,
                                             "load": 0.0, "load_site": ""},
                                    "_roller_contact": set()}
        self.workers = [{"id": "HW-{}".format(i + 1), "type": "worker", "x": -30.0 + 3 * i,
                         "z": -30.0, "home": (-30.0 + 3 * i, -30.0), "state": "idle",
                         "machine": None, "repair": 0.0, "blocked_by": "", "yaw": 0.0, "fault": 0.0,
                         "goal": None, "test_task": None, "test_elapsed": 0.0, "light": "", "crew_task": ""}
                        for i in range(5)]
        self.tasks = []
        self.terrain = {}
        for site in self.sites:
            self._add_tasks(site)

    def _add_tasks(self, site):
        cols, rows = math.ceil(site["width"] / CELL), math.ceil(site["length"] / CELL)
        count = cols * rows
        self.terrain[site["id"]] = {
            "site": site["id"], "cols": cols, "rows": rows, "revision": 0,
            "elevations": [0.0] * count, "passes": [0] * count,
            "excavated": [False] * count, "graded": [False] * count,
            "moisture_pct": 12.0, "stockpile_m3": 0.0, "cut_m3": 0.0, "fill_m3": 0.0,
        }
        x, z = site["x"], site["z"]
        hx, hz = site["width"] / 2.0, site["length"] / 2.0
        area = site["width"] * site["length"] / 96.0
        height = site["height"] / 2.4
        offset = TRAVEL_RADIUS["concrete_pump"] + CLEARANCE + 0.5
        excavator_offset = TRAVEL_RADIUS["excavator"] + CLEARANCE + 0.5
        definitions = [
            ("exc-west", "Excavate W", "excavate", [], (x - hx - excavator_offset, z), 14 * area),
            ("exc-east", "Excavate E", "excavate", [], (x + hx + excavator_offset, z), 14 * area),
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
                               "finished": 0.0, "start": -1.0, "end": -1.0, "review": None,
                               "work_queue": None, "work_cursor": 0, "work_credit": 0.0,
                               "monitor": None, "field_tests": [], "test_indices": [], "test_revision": -1,
                               "scan_cells": set(), "scan_revision": -1,
                               "phase": "formwork" if kind == "wall" else "",
                               "phase_progress": 0.0, "phase_reviews": [],
                               "poured_sections": [0.0] * CONCRETE_SECTIONS if kind == "wall" else [],
                               "work_x": point[0], "work_z": point[1]})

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
        if self._is_manual(machine["id"]):
            return TRAVEL_RADIUS[machine["type"]]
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
        offset = TRAVEL_RADIUS["concrete_pump"] + CLEARANCE + 0.5
        return max(WORK_RADIUS["concrete_pump"], math.hypot(length / 2.0, offset) + 2.0)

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
        offset = TRAVEL_RADIUS["concrete_pump"] + CLEARANCE + 0.5
        wall_positions = ((x, z + length / 2 + offset, width),
                          (x, z - length / 2 - offset, width),
                          (x + width / 2 + offset, z, length),
                          (x - width / 2 - offset, z, length))
        wall_positions = [(*rotate_point(values, wx, wz), side) for wx, wz, side in wall_positions]
        if any(math.hypot(wx - machine["home"][0], wz - machine["home"][1])
               < self._wall_radius(side) + TRAVEL_RADIUS[machine["type"]] + CLEARANCE
               for wx, wz, side in wall_positions for machine in self.machines.values()):
            raise ValueError("Wall work area is too close to fleet staging")
        px, pz, radius, _ = self._stockpile(dict(values, id="S{}".format(self.next_site)))
        if any(math.hypot(px - actor["x"], pz - actor["z"]) < radius + self._radius(actor) + CLEARANCE
               for actor in list(self.machines.values()) + self.workers):
            raise ValueError("Stockpile work area is occupied by a machine or worker")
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
        if action not in ("start", "reset", "approve", "defect", "speed", "random_faults", "condition", "morning"):
            raise ValueError("Expected job action: start, reset, approve, defect, speed, random_faults, condition or morning")
        if action == "speed" and (type(data.get("speed")) is not int or data["speed"] not in (1, FAST_FORWARD)):
            raise ValueError("Speed must be 1 or {}".format(FAST_FORWARD))
        if action == "random_faults" and type(data.get("enabled")) is not bool:
            raise ValueError("enabled must be a boolean")
        with self.lock:
            now = self.clock()
            self._advance(now)
            if action == "speed" and self.manual and data["speed"] != 1:
                raise ValueError("Manual control requires 1x speed")
            if action == "reset":
                self.reset_locked()
            elif action == "morning":
                minutes = self._clock_minutes(now)
                if self._on_shift(now):
                    raise ValueError("Skip to morning is available only outside work hours")
                skipped = (SHIFT_START - minutes) % DAY_MINUTES
                self.clock_offset += skipped
                if self.running:
                    self.elapsed += skipped * self.speed
                    self._step_concrete(skipped * self.speed)
                self._log("Skipped overnight to 07:00")
            elif action == "condition":
                site_id = data.get("site")
                if not any(site["id"] == site_id for site in self.sites):
                    raise ValueError("Select a site to condition")
                task = self._task(site_id + "/compact")
                if task["status"] not in ("ready", "assigned") or not task["attempts"]:
                    raise ValueError("Condition soil only after a failed compaction inspection and before rework")
                terrain = self.terrain[site_id]
                terrain["moisture_pct"] = OPTIMUM_MOISTURE
                terrain["passes"] = [0] * len(terrain["passes"])
                terrain["revision"] += 1
                task.update(work_queue=None, work_cursor=0, work_credit=0.0, progress=0.0)
                self._log("{} simulated moisture conditioning; recompaction required".format(site_id))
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
                if not self._acceptance_ready(task["site"]):
                    raise ValueError("Current surface, roller and field-test evidence is required before sign-off")
                task["status"] = "done"
                task["end"] = self.elapsed
                self._log("Supervisor approved {} simulated earthwork handoff".format(task["site"]))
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
            if (machine["fault"], machine["fault_kind"]) != (float(severity), kind if severity > 0 else ""):
                machine["_fault_revision"] = machine.get("_fault_revision", 0) + 1
                for worker in self.workers:
                    if worker["machine"] == ident:
                        worker["repair"] = 0.0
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
    def _is_manual(self, unit):
        return self.manual is not None and self.manual["unit"] == unit

    def _manual_actor(self, unit):
        if unit in self.drones:
            return self.drones[unit]
        if unit in self.machines:
            return self.machines[unit]
        worker = next((w for w in self.workers if w["id"] == unit), None)
        if worker is None:
            raise ValueError("Unknown unit")
        return worker

    def manual_control(self, data):
        if not isinstance(data, dict):
            raise ValueError("Expected manual-control object")
        action = data.get("action")
        if action not in ("take", "input", "stop", "rearm", "release", "assign"):
            raise ValueError("Expected take, input, stop, rearm, release or assign")
        command = {}
        if action == "input":
            for name in ("forward", "strafe", "turn", "lift", "stick", "curl", "slew", "heading"):
                value = data.get(name, 0)
                limit = 360 if name == "heading" else 1
                if type(value) not in (int, float) or not math.isfinite(value) or abs(value) > limit:
                    raise ValueError("Invalid manual axis: " + name)
                command[name] = value
            for name in ("enable", "work", "vibration", "sprint"):
                if type(data.get(name, False)) is not bool:
                    raise ValueError(name + " must be a boolean")
                command[name] = data.get(name, False)
            if type(data.get("seq")) is not int or data["seq"] < 0:
                raise ValueError("Expected nonnegative input sequence")
            if not isinstance(data.get("work_step", ""), str):
                raise ValueError("work_step must be a string")
            command["work_step"] = data.get("work_step", "")
        with self.lock:
            now = self.clock()
            self._advance(now)
            if action == "take":
                unit = data.get("unit")
                if not isinstance(unit, str):
                    raise ValueError("Select a unit")
                actor = self._manual_actor(unit)
                if self.manual and not (self._is_manual(unit) and self.manual["stopped"]
                                        and now - self.manual["last_input"] > 2):
                    raise ValueError("Return the controlled unit to auto before taking another")
                self.manual = {"unit": unit, "token": uuid.uuid4().hex, "last_input": now, "seq": -1,
                               "command": {}, "stopped": not self._on_shift(now),
                               "note": "Press G to enable controls" if self._on_shift(now) else "Off shift until 07:00",
                               "work_down": False}
                if unit not in self.drones:
                    actor["_park_goal"] = None
                    actor["_parked"] = False
                    if actor["type"] == "excavator":
                        actor["_unload_goal"] = None
                if actor.get("test_task"):
                    actor.update(test_elapsed=0.0, _sample_phase="setup", _pending_sample=None)
                self.speed = 1
                self._log("Manual takeover: " + unit)
                return dict(self._snapshot(), control_token=self.manual["token"])
            if self.manual is None or data.get("token") != self.manual["token"]:
                raise ValueError("Manual-control ownership expired or unavailable")
            actor = self._manual_actor(self.manual["unit"])
            if action == "input":
                if data["seq"] <= self.manual["seq"]:
                    raise ValueError("Stale manual input sequence")
                self.manual.update(command=command if self._on_shift(now) else {}, seq=data["seq"], last_input=now)
            elif action == "stop":
                self.manual.update(stopped=True, command={}, note="Simulated stop latched; RE-ARM then enable controls")
            elif action == "rearm":
                if not self._on_shift(now):
                    raise ValueError("Off shift until 07:00")
                if self.manual["command"].get("enable", False):
                    raise ValueError("Disable controls before re-arming")
                self.manual.update(stopped=False, last_input=now, note="Re-armed; press G to enable controls")
            elif action == "release":
                unit = self.manual["unit"]
                if actor.get("task") and unit not in self.drones:
                    task = self._task(actor["task"])
                    task["work_queue"] = None
                if unit.startswith("HW-"):
                    if actor["test_task"]:
                        actor.update(test_elapsed=0.0, _sample_phase="setup", _pending_sample=None)
                    actor["state"] = ("crew_travel" if actor["crew_task"] else "sampling" if actor["test_task"]
                                      else "travelling" if actor["machine"] else "light_travel" if actor["light"]
                                      else "returning")
                if unit in self.drones:
                    if actor["task"]:
                        actor.update(state="flying", scan=0.0)
                    else:
                        actor["_last_site"] = actor.get("_last_site") or self._nearest_site(actor)
                        actor["_parking"] = bool(actor["_last_site"])
                self.manual = None
                self._log("Returned to auto: " + unit)
                if actor.get("tool", {}).get("load", 0) > 1e-8:
                    self._log(unit + " will unload carried soil before resuming work")
            elif action == "assign":
                if self.manual["stopped"]:
                    raise ValueError("Re-arm before assigning manual work")
                self._assign_manual(actor, data.get("target"))
                self.manual.update(command={}, work_down=False)
            return self._snapshot()

    def _assign_manual(self, actor, target):
        if not isinstance(target, str):
            raise ValueError("Select an available assignment")
        if not self.running:
            raise ValueError("Start or resume the job before selecting work")
        if self.manual["unit"] in self.drones:
            raise ValueError("Drone surveys use the inspection queue")
        if actor["type"] == "worker":
            if actor["test_task"] or actor["machine"] or actor["crew_task"] or actor["light"]:
                raise ValueError("Finish the worker's current assignment first")
            if target in self.machines:
                if self.machines[target]["fault"] <= 0 or any(w["machine"] == target for w in self.workers):
                    raise ValueError("Repair is unavailable or already assigned")
                actor.update(machine=target, repair=0.0, goal=None)
                actor["_last_site"] = self._nearest_site(self.machines[target])
            else:
                task = next((t for t in self.tasks if t["id"] == target), None)
                if (task and task["kind"] == "wall" and task["status"] == "crew"
                        and sum(w["crew_task"] == target for w in self.workers)
                        < (2 if task["phase"] == "reinforcement" else 1)):
                    actor.update(crew_task=target, state="crew_travel")
                    actor["_last_site"] = task["site"]
                elif (task and task["status"] == "field_test"
                      and not any(w["test_task"] == target for w in self.workers)):
                    actor.update(test_task=target, test_elapsed=0.0, _sample_phase="setup", _pending_sample=None)
                    actor["_last_site"] = task["site"]
                else:
                    raise ValueError("Field tests or construction work are unavailable or already assigned")
            return
        if actor["task"]:
            raise ValueError("Finish the current assignment or return it to auto first")
        task = next((t for t in self.tasks if t["id"] == target), None)
        if (task is None or task["status"] != "ready" or KIND_TO_TYPE.get(task["kind"]) != actor["type"]
                or not all(self._task(dep)["status"] == "done" for dep in task["deps"])):
            raise ValueError("Task is not ready for this machine")
        if actor["fault"] > 0:
            raise ValueError("Faulted machines cannot accept work")
        if task["kind"] == "wall" and task["phase"] != "pour":
            raise ValueError("Formwork and reinforcement must pass before assigning a pump")
        if (task["kind"] == "compact" and task["attempts"]
                and abs(self.terrain[task["site"]]["moisture_pct"] - OPTIMUM_MOISTURE) > MOISTURE_TOLERANCE):
            raise ValueError("Condition soil before recompacting")
        if any(ident != actor["id"] for ident in self._blockers(task)):
            raise ValueError("Work area is occupied")
        if any(other is not task and other["status"] in ("assigned", "running", "inspect", "inspecting", "field_test", "crew", "curing")
               and math.hypot(task["x"] - other["x"], task["z"] - other["z"])
               < self._work_radius(task) + self._work_radius(other) + CLEARANCE for other in self.tasks):
            raise ValueError("Work area is reserved by another task")
        actor["task"] = task["id"]
        actor["_last_site"] = task["site"]
        actor["_park_goal"] = None
        task.update(machine=actor["id"], status="assigned")
        if task["start"] < 0:
            task["start"] = self.elapsed

    def _ground_height(self, x, z):
        for site in self.sites:
            xx, zz = rotate_point(site, x, z, inverse=True)
            u, v = (xx - site["x"]) / site["width"] + 0.5, (zz - site["z"]) / site["length"] + 0.5
            if 0 <= u < 1 and 0 <= v < 1:
                terrain = self.terrain[site["id"]]
                return terrain["elevations"][int(v * terrain["rows"]) * terrain["cols"] + int(u * terrain["cols"])]
        return 0.0

    def _tool_point(self, actor):
        tool = actor["tool"]
        angle = math.radians(actor["yaw"] + tool["slew"])
        if actor["type"] == "excavator":
            boom, stick, curl = (math.radians(tool[k]) for k in ("boom", "stick", "curl"))
            reach = 0.5 + 3 * math.cos(boom) + 2 * math.cos(stick - boom) + 0.5 * math.cos(stick + curl - boom)
            height = 1.6 + 3 * math.sin(boom) - 2 * math.sin(stick - boom) - 0.5 * math.sin(stick + curl - boom)
        else:
            reach = tool["extension"] if actor["type"] == "concrete_pump" else 2.1 if actor["type"] == "dozer" else 1.45
            height = tool["hoist"] if actor["type"] == "concrete_pump" else tool["blade"] if actor["type"] == "dozer" else 0
        return (actor["x"] + math.sin(angle) * reach,
                self._ground_height(actor["x"], actor["z"]) + height, actor["z"] + math.cos(angle) * reach)

    def _manual_drive(self, actor, command, dt):
        walking = actor["type"] == "worker"
        actor["yaw"] = command["heading"] % 360 if walking else (actor["yaw"] + command["turn"] * 55 * dt) % 360
        angle = math.radians(actor["yaw"])
        forward, strafe = command["forward"], command["strafe"] if walking else 0
        scale = max(1.0, math.hypot(forward, strafe))
        speed = MACHINE_TYPES[actor["type"]][1] * self._eff(actor) * (2 if walking and command.get("sprint") else 1)
        point = (actor["x"] + (math.sin(angle) * forward + math.cos(angle) * strafe) / scale * speed * dt,
                 actor["z"] + (math.cos(angle) * forward - math.sin(angle) * strafe) / scale * speed * dt)
        radius = TRAVEL_RADIUS[actor["type"]]
        obstacles, buildings = self._obstacles(actor)
        # Workers also need access to the perimeter floodlights outside the planning boundary.
        field_half = FIELD_HALF + 10 if walking else FIELD_HALF
        if max(abs(point[0]), abs(point[1])) > field_half - radius:
            actor["blocked_by"] = "field boundary"
        elif not self._segment_clear((actor["x"], actor["z"]), point, obstacles, buildings):
            actor["blocked_by"] = "manual path obstructed"
        else:
            actor["x"], actor["z"] = point
            actor["blocked_by"] = ""

    def _step_manual(self, actor, dt):
        control = self.manual
        command = control["command"]
        if control["stopped"] or not command.get("enable", False):
            if actor.get("test_task"):
                actor["test_elapsed"] = 0.0
                actor["state"] = "sampling"
            if actor.get("crew_task"):
                actor["state"] = "crew_wait"
            elif actor.get("light"):
                actor["state"] = "light_wait"
            elif actor.get("machine") and actor["type"] == "worker":
                actor["state"] = "repair_wait"
            return
        if actor.get("fault", 0) > 0:
            control["note"] = "Unit fault: stopped for repair"
            return
        control["note"] = ""
        if control["unit"] in self.drones:
            self._manual_drone(command, dt, actor)
            return
        previous = (actor["x"], actor["z"])
        old_tip = self._tool_point(actor) if "tool" in actor else None
        self._manual_drive(actor, command, dt)
        if actor["blocked_by"]:
            control["note"] = actor["blocked_by"]
        if actor["type"] == "worker":
            self._manual_worker(actor, command, dt)
            return
        tool = actor["tool"]
        old_curl = tool["curl"]
        for name, axis, speed, low, high in (
                ("boom", "lift", 20, -10, 65), ("stick", "stick", 25, 5, 145),
                ("curl", "curl", 40, -60, 100), ("slew", "slew", 35, -180, 180)):
            tool[name] = max(low, min(high, tool[name] + command[axis] * speed * dt))
        tool["blade"] = max(-1.2, min(1.5, tool["blade"] + command["lift"] * 0.5 * dt))
        tool["hoist"] = max(0, min(12, tool["hoist"] + command["lift"] * dt))
        tool["extension"] = max(2, min(12, tool["extension"] + command["stick"] * dt))
        point = self._tool_point(actor)
        if actor["type"] == "excavator" and tool["load"] > 0 and command["curl"] < 0 and point[1] > 0.3:
            site = self._site(tool["load_site"])
            x, z, radius, _ = self._stockpile(site)
            if math.hypot(point[0] - x, point[2] - z) <= radius + 1:
                self.terrain[site["id"]]["stockpile_m3"] += tool["load"]
                tool.update(load=0.0, load_site="")
                control["note"] = "Bucket emptied into stockpile"
        task = self._task(actor["task"]) if actor["task"] else None
        if not task or not self.running or task["status"] not in ("assigned", "running"):
            if not control["note"]:
                control["note"] = "Drive only: select ready work or wait for inspection"
            return
        if not all(self._task(dep)["status"] == "done" for dep in task["deps"]):
            control["note"] = "Task prerequisites incomplete"
            return
        blockers = self._work_blockers(actor)
        if blockers:
            control["note"] = "Tool clearance blocked: " + ", ".join(blockers)
            return
        if (task["kind"] == "compact" and task["attempts"]
                and abs(self.terrain[task["site"]]["moisture_pct"] - OPTIMUM_MOISTURE) > MOISTURE_TOLERANCE):
            control["note"] = "Condition soil before recompacting"
            return
        task.update(status="running", manual_work=True)
        if task["kind"] == "wall":
            self._manual_pour(actor, task, command, dt)
        else:
            self._manual_terrain(actor, task, command, dt, previous, old_tip, point, tool["curl"] > old_curl)
        if task["kind"] == "wall":
            return
        terrain_complete = (task["kind"] != "wall" and task["progress"] >= 1 - 1e-9
                            and (task["kind"] != "compact" or not task["attempts"] or all(
                                self._density(self.terrain[task["site"]], i) >= DENSITY_TARGET
                                for i in self._terrain_cells(task))))
        if terrain_complete:
            if task["kind"] == "excavate" and tool["load"] > 1e-8:
                task["progress"] = 0.999
                control["note"] = "Coverage complete: empty the bucket at the stockpile"
                return
            task["progress"] = 1.0
        if terrain_complete and tool["load"] < 1e-8:
            task.update(status="inspect", progress=1.0, finished=self.elapsed, work_queue=None)
            self._log("Manual work ready for inspection: " + task["name"])

    @staticmethod
    def _distance_to_segment(point, start, end):
        dx, dz = end[0] - start[0], end[1] - start[1]
        length = dx * dx + dz * dz
        t = max(0, min(1, ((point[0] - start[0]) * dx + (point[1] - start[1]) * dz) / length)) if length else 0
        return math.hypot(point[0] - start[0] - t * dx, point[1] - start[1] - t * dz)

    def _terrain_progress(self, task):
        cells = self._terrain_cells(task)
        terrain = self.terrain[task["site"]]
        if task["kind"] == "compact":
            return sum(min(COMPACTION_PASSES, terrain["passes"][i]) for i in cells) / (len(cells) * COMPACTION_PASSES)
        return sum(self._cell_finished(task, i) for i in cells) / len(cells)

    def _manual_terrain(self, actor, task, command, dt, previous, old_tip, tip, curling):
        terrain, site, tool = self.terrain[task["site"]], self._site(task["site"]), actor["tool"]
        cells = self._terrain_cells(task)
        radius = 0.65 if task["kind"] == "excavate" else 1.5 if task["kind"] == "grade" else 1.0
        start, end = (old_tip[0], old_tip[2]), (tip[0], tip[2])
        contact = {i for i in cells if self._distance_to_segment(self._cell_point(task, i), start, end) <= radius}
        moved = math.dist(previous, (actor["x"], actor["z"])) > 0.005
        area = site["width"] * site["length"] / (terrain["cols"] * terrain["rows"])
        changed = False
        for index in contact:
            current = terrain["elevations"][index]
            if task["kind"] == "compact":
                moisture_factor = max(0.2, 1.0 - abs(terrain["moisture_pct"] - OPTIMUM_MOISTURE) / 10.0)
                required = max(COMPACTION_PASSES, math.ceil((DENSITY_TARGET - 88.0) / (2.5 * moisture_factor)))
                if moved and command["vibration"] and index not in actor["_roller_contact"] and terrain["passes"][index] < required:
                    terrain["passes"][index] += 1
                    changed = True
            elif task["kind"] == "excavate" and curling and tip[1] <= current + 0.05:
                depth = min(0.6 * dt, max(0, current - PAD_ELEVATION),
                            max(0, (1.5 - tool["load"]) / area), max(0, current - tip[1]))
                if depth > 1e-8 and self._set_elevation(terrain, site, index, current - depth):
                    volume = depth * area
                    terrain["stockpile_m3"] = max(0, terrain["stockpile_m3"] - volume)
                    tool["load"] += volume
                    tool["load_site"] = task["site"]
                    terrain["excavated"][index] = current - depth <= PAD_ELEVATION + 1e-6
                    changed = True
            elif task["kind"] == "grade" and moved and abs(tip[1] - PAD_ELEVATION) <= 0.08:
                elevation = current + max(-0.5 * dt, min(0.5 * dt, PAD_ELEVATION - current))
                if self._set_elevation(terrain, site, index, elevation):
                    terrain["graded"][index] = abs(elevation - PAD_ELEVATION) <= 0.05
                    changed |= abs(elevation - current) > 1e-8
        if task["kind"] == "compact":
            actor["_roller_contact"] = {i for i in cells
                                        if math.dist(self._cell_point(task, i), end) <= radius}
        if changed:
            terrain["revision"] += 1
        task["work_x"], task["work_z"] = tip[0], tip[2]
        task["progress"] = self._terrain_progress(task)
        self.manual["note"] = ("Bucket {:.2f}/1.50 m3; dump at stockpile marker".format(tool["load"])
                               if task["kind"] == "excavate" else "Manual coverage {:.0f}%".format(task["progress"] * 100))

    def _worker_step(self, worker):
        reason = ""
        if worker["crew_task"]:
            task = self._task(worker["crew_task"])
            if task["status"] != "crew":
                return None
            section = min(CONCRETE_SECTIONS - 1, int(task["phase_progress"] * CONCRETE_SECTIONS))
            key = "crew/{}/{}/{}/{}".format(task["id"], task["phase"], len(task["phase_reviews"]), section)
            label = ("BUILD FORMWORK" if task["phase"] == "formwork" else "TIE REBAR")
            index, count = section + 1, CONCRETE_SECTIONS
            progress = task["phase_progress"] * CONCRETE_SECTIONS - section
            point, radius = self._crew_target(task, worker), 0.45
            if not self.running:
                reason = "Resume the job before assembling."
            elif task["phase"] == "reinforcement" and not self._crew_ready(task):
                reason = "Two workers must reach their rebar markers."
        elif worker["test_task"]:
            task = self._task(worker["test_task"])
            index, count = len(task["field_tests"]) + 1, len(task["test_indices"])
            phase = worker.get("_sample_phase", "setup")
            key = "sample/{}/{}/{}/{}".format(task["id"], task["test_revision"], index, phase)
            label = {"setup": "PLACE GAUGE", "reading": "RUN READING", "record": "RECORD RESULT"}[phase]
            progress = 1.0 if phase == "record" else worker["test_elapsed"] / FIELD_TEST_SECONDS if phase == "reading" else 0
            point, radius = self._cell_point(task, task["test_indices"][index - 1]), 0.7
            nearby = [machine["id"] for machine in self.machines.values()
                      if math.dist((machine["x"], machine["z"]), point) < self._radius(machine) + 1]
            if task["test_revision"] != self.terrain[task["site"]]["revision"]:
                reason = "Terrain changed; sample evidence is stale."
            elif nearby:
                reason = "Sample access blocked: " + ", ".join(nearby)
        elif worker["machine"]:
            machine = self.machines[worker["machine"]]
            count = 3
            index = min(count, int(worker["repair"] * count + 1e-9) + 1)
            labels = ("REVIEW FAULT", "SERVICE COMMS" if machine["fault_kind"] == "comms" else "SERVICE FAULT",
                      "VERIFY REPAIR")
            label = labels[index - 1]
            key = "repair/{}/{}/{}/{}".format(machine["id"], machine.get("_fault_revision", 0),
                                              machine["fault_kind"], index)
            progress = max(0.0, min(1.0, worker["repair"] * count - (index - 1)))
            point = (machine["x"], machine["z"])
            radius = self._radius(machine) + WORKER_RADIUS + CLEARANCE + 1
            if machine["fault"] <= 0:
                reason = "Machine no longer needs repair."
        elif worker["light"]:
            light = next(item for item in self.lights if item["id"] == worker["light"])
            key, label = "light/" + light["id"], "ERECT " + light["id"]
            index, count, progress = 1, 1, light["progress"]
            point, radius = (light["x"], light["z"]), 0.6
        else:
            return None
        distance = max(0.0, math.dist((worker["x"], worker["z"]), point) - radius)
        if not reason and distance > 0:
            reason = "Walk {:.1f} m closer to the green marker.".format(distance)
        result = dict(key=key, label=label, index=index, count=count, progress=progress,
                      x=point[0], z=point[1], radius=radius, distance=distance,
                      ready=not reason, reason=reason)
        if worker["test_task"]:
            result["phase"] = phase
        elif worker["machine"]:
            result["category"] = "repair"
        return result

    def _manual_worker(self, worker, command, dt):
        step = self._worker_step(worker)
        stationary = not any(command[k] for k in ("forward", "strafe"))
        requested = command.get("work_step", "")
        working = (command["work"] and stationary and step is not None and step["ready"]
                   and (not requested or requested == step["key"]))
        if step:
            self.manual["note"] = step["reason"] or (
                "Use each step button" if worker["test_task"] or worker["machine"]
                else "Use the step button or left mouse to work")
        else:
            self.manual["note"] = "Walk freely or select an unassigned repair / field test / wall crew task"
        if worker["crew_task"]:
            self._step_crew(worker, dt, manual=True, working=working)
        elif worker["test_task"]:
            task = self._task(worker["test_task"])
            if task["test_revision"] != self.terrain[task["site"]]["revision"]:
                self._step_field_test(worker, dt, manual=True)
            elif step["distance"] > 0 or not stationary:
                worker.update(test_elapsed=0.0, _sample_phase="setup", _pending_sample=None, state="sampling")
            elif working and requested == step["key"]:
                phase = worker.get("_sample_phase", "setup")
                if phase == "setup":
                    worker.update(_sample_phase="reading", state="sampling")
                elif phase == "reading":
                    self._step_field_test(worker, dt, manual=True)
                elif phase == "record":
                    self._record_field_sample(worker, task, worker["_pending_sample"])
            else:
                worker["test_elapsed"] = 0.0
                worker["state"] = "sampling"
        elif worker["machine"]:
            machine = self.machines[worker["machine"]]
            worker["state"] = "repairing" if working and requested == step["key"] else "repair_wait"
            if machine["fault"] <= 0:
                worker.update(machine=None, repair=0.0)
            elif working and requested == step["key"]:
                boundary = step["index"] / step["count"]
                worker["repair"] = min(boundary, worker["repair"] + dt / REPAIR_SECONDS)
                if worker["repair"] >= 1:
                    machine.update(fault=0.0, fault_kind="")
                    self._log("Manual repair completed: " + machine["id"])
                    worker.update(machine=None, repair=0.0)
        elif worker["light"]:
            self._step_light(worker, dt, manual=True, working=working)

    def _drone_queue(self, drone):
        kind = DRONE_ROLES[drone["id"]][2]
        return sorted((t for t in self.tasks if t["status"] == "inspect" and t["kind"] == kind),
                      key=lambda t: t["finished"])

    def _manual_drone(self, command, dt, drone=None):
        drone = self.drone if drone is None else drone
        drone["yaw"] = command["heading"] % 360
        angle = math.radians(drone["yaw"])
        forward, strafe = command["forward"], command["strafe"]
        scale = max(1, math.hypot(forward, strafe))
        drone["x"] = max(-FIELD_HALF, min(FIELD_HALF, drone["x"] + (
            math.sin(angle) * forward + math.cos(angle) * strafe) / scale * 5 * dt))
        drone["z"] = max(-FIELD_HALF, min(FIELD_HALF, drone["z"] + (
            math.cos(angle) * forward - math.sin(angle) * strafe) / scale * 5 * dt))
        drone["alt"] = max(0, min(30, drone["alt"] + command["lift"] * 3 * dt))
        drone["gimbal"] = max(-85, min(15, drone["gimbal"] + command["stick"] * 30 * dt))
        if not drone["task"]:
            queue = self._drone_queue(drone)
            if not queue or not self.running:
                self.manual["note"] = "Free flight; no {} inspection queued".format(DRONE_ROLES[drone["id"]][2])
                return
            drone["task"] = queue[0]["id"]
            drone["_last_site"] = queue[0]["site"]
            queue[0]["status"] = "inspecting"
        task = self._task(drone["task"])
        terrain = self.terrain[task["site"]]
        if task["scan_revision"] != terrain["revision"]:
            task.update(scan_cells=set(), scan_revision=terrain["revision"])
        indices = self._terrain_cells(task)
        if command["work"] and 8 <= drone["alt"] <= 16 and drone["gimbal"] <= -35:
            radius = drone["alt"] * 0.25
            task["scan_cells"].update(i for i in indices
                                      if math.dist(self._cell_point(task, i), (drone["x"], drone["z"])) <= radius)
        drone["scan"] = len(task["scan_cells"]) / len(indices)
        self.manual["note"] = "Survey {:.0f}%: hold left mouse at 8-16 m, downward camera".format(drone["scan"] * 100)
        if drone["scan"] >= 1:
            self._finish_inspection(task, drone["id"])
            drone.update(task=None, state="idle", scan=0.0)
            drone["_parking"] = True

    def _wall_target(self, task, section=None, stand_off=0.0):
        site = self._site(task["site"])
        part = task["part"]
        along_x = part in ("wall-north", "wall-south")
        length = site["width"] if along_x else site["length"]
        if section is None:
            section = next((i for i, value in enumerate(task["poured_sections"]) if value < 1.0 - 1e-9), CONCRETE_SECTIONS - 1)
        offset = (section + 0.5) / CONCRETE_SECTIONS - 0.5
        x = site["x"] + (length * offset if along_x else (site["width"] / 2 + 0.2 + stand_off) * (1 if part == "wall-east" else -1))
        z = site["z"] + (length * offset if not along_x else (site["length"] / 2 + 0.2 + stand_off) * (1 if part == "wall-north" else -1))
        return rotate_point(site, x, z)

    def _crew_target(self, task, worker=None):
        section = min(CONCRETE_SECTIONS - 1, int(task["phase_progress"] * CONCRETE_SECTIONS))
        crew = [w for w in self.workers if w["crew_task"] == task["id"]]
        slot = crew.index(worker) if worker in crew else 0
        return self._wall_target(task, section, stand_off=1.2 + 1.4 * slot)

    def _crew_ready(self, task):
        crew = [w for w in self.workers if w["crew_task"] == task["id"]]
        return len(crew) >= 2 and all(
            math.dist((worker["x"], worker["z"]), self._crew_target(task, worker)) <= 0.45
            for worker in crew[:2])

    def _dispatch_crews(self):
        if not self.running:
            return
        for task in sorted(self.tasks, key=lambda t: t["phase"] != "reinforcement"):
            if task["kind"] != "wall" or task["status"] != "crew":
                continue
            assigned = [w for w in self.workers if w["crew_task"] == task["id"]]
            required = 2 if task["phase"] == "reinforcement" else 1
            if len(assigned) >= required:
                continue
            available = [w for w in self.workers if (w["state"] in ("idle", "returning") or w["light"])
                         and not self._is_manual(w["id"])]
            if not available and required == 2:
                available = [w for w in self.workers if w["crew_task"] and not self._is_manual(w["id"])
                             and self._task(w["crew_task"])["phase"] == "formwork"]
            if not available:
                task["note"] = "waiting for {} workers ({}/{})".format(task["phase"], len(assigned), required)
                continue
            point = self._crew_target(task)
            worker = min(available, key=lambda w: math.dist((w["x"], w["z"]), point))
            self._release_light_worker(worker)
            worker["crew_task"] = ""
            worker.update(crew_task=task["id"], state="crew_travel")
            worker["_last_site"] = task["site"]
            worker["_park_goal"] = None
            self._log("{} assigned {}: {}".format(worker["id"], task["phase"], task["name"]))

    def _step_crew(self, worker, dt, manual=False, working=True):
        task = self._task(worker["crew_task"])
        if task["status"] != "crew":
            worker.update(crew_task="", state="returning")
            return
        if not self.running:
            worker["state"] = "crew_wait"
            return
        point = self._crew_target(task, worker)
        moving = math.dist((worker["x"], worker["z"]), point) > 0.45 if manual else self._move(worker, point, dt)
        worker["state"] = "crew_travel" if moving else "assembling" if working else "crew_wait"
        task["note"] = "{}: {} {}".format(worker["id"], task["phase"], worker["state"])
        if moving or not working:
            return
        if task["phase"] == "reinforcement":
            if not self._crew_ready(task):
                worker["state"] = "crew_wait"
                task["note"] = "waiting for two workers at rebar section"
                return
            crew = [w for w in self.workers if w["crew_task"] == task["id"]]
            controller = next((w for w in crew if self._is_manual(w["id"])), crew[0])
            if worker is not controller:
                return
        wall = self._wall_target(task, min(CONCRETE_SECTIONS - 1, int(task["phase_progress"] * CONCRETE_SECTIONS)))
        worker["yaw"] = math.degrees(math.atan2(wall[0] - worker["x"], wall[1] - worker["z"])) % 360
        section_end = (int(task["phase_progress"] * CONCRETE_SECTIONS) + 1) / CONCRETE_SECTIONS
        self._advance_concrete_phase(task, dt, limit=section_end)
        if task["status"] != "crew":
            self._log("{} completed wall assembly: {}".format(worker["id"], task["name"]))
            worker.update(crew_task="", state="returning")

    def _manual_pour(self, actor, task, command, dt):
        tip = self._tool_point(actor)
        target = self._wall_target(task)
        height = self._site(task["site"])["height"]
        self.manual["note"] = "Aim at green section; hold left mouse to pump at wall-top height"
        if command["work"] and math.dist((tip[0], tip[2]), target) <= 0.75 and height - 0.3 <= tip[1] <= height + 1.0:
            self._pour_concrete(task, actor, dt)

    def _concrete_review(self, task, phase, passed):
        self.survey_count += 1
        review = {"id": self.survey_count, "task": task["id"], "site": task["site"],
                  "name": task["name"] + " " + phase, "attempt": task["attempts"] + 1,
                  "machine": task["machine"] or "", "sample_time": self.elapsed,
                  "source": "simulated workflow check (no physical inspection)",
                  "unit": "checks", "tolerance": 0.0, "cols": 0, "rows": 0, "cells": [],
                  "within": 1.0 if passed else 0.0, "verdict": "PASS" if passed else "FAIL",
                  "defect": not passed, "samples": 1, "in_tolerance": int(passed),
                  "mean_abs": 0.0, "max_abs": 0.0, "phase": phase}
        task["phase_reviews"].append(dict(review))
        task["review"] = dict(review)
        self.survey = review
        self._log("{} {} simulated check: {}".format(task["name"], phase, review["verdict"]))
        return review

    def _step_concrete(self, dt):
        if not self.running:
            return
        for task in self.tasks:
            if task["kind"] != "wall" or task["status"] != "curing":
                continue
            self._advance_concrete_phase(task, dt)

    def _advance_concrete_phase(self, task, dt, limit=1.0):
        phase = task["phase"]
        duration = CONCRETE_CURE_SECONDS if phase == "curing" else max(2.0, task["duration"] * 0.5)
        task["phase_progress"] = min(limit, task["phase_progress"] + dt / duration)
        base = {"formwork": 0.0, "reinforcement": 0.25, "curing": 0.75}[phase]
        task["progress"] = base + 0.25 * task["phase_progress"]
        if task["phase_progress"] < 1:
            return
        if phase == "curing":
            self._concrete_review(task, phase, True)
            task.update(status="done", phase="complete", progress=1.0, end=self.elapsed,
                        note="demo curing timer complete; no strength certification")
            return
        passed = not self.force_defect
        self.force_defect = False
        self._concrete_review(task, phase, passed)
        task["phase_progress"] = 0.0
        if not passed:
            task["attempts"] += 1
            task["progress"] = base
            task["note"] = "simulated {} check failed; rework required".format(phase)
            return
        if phase == "formwork":
            task.update(phase="reinforcement", progress=0.25, note="worker: reinforcement")
        else:
            task.update(phase="pour", status="ready", progress=0.5, note="ready for concrete pump")

    def _pour_concrete(self, task, machine, dt):
        if task["phase"] != "pour":
            raise ValueError("Concrete pour requires completed formwork and reinforcement checks")
        section = next((i for i, value in enumerate(task["poured_sections"]) if value < 1.0 - 1e-9), None)
        if section is None:
            raise ValueError("Concrete pour already complete")
        task["poured_sections"][section] = min(1.0, task["poured_sections"][section]
                                                + dt * CONCRETE_SECTIONS / task["duration"])
        fraction = sum(task["poured_sections"]) / CONCRETE_SECTIONS
        task["phase_progress"] = fraction
        task["progress"] = 0.5 + 0.25 * fraction
        task["work_x"], task["work_z"] = self._wall_target(task)
        if fraction >= 1.0 - 1e-9:
            self._concrete_review(task, "pour", True)
            task.update(status="curing", phase="curing", phase_progress=0.0, progress=0.75,
                        note="demo curing timer; pump released")
            if machine["task"] == task["id"]:
                machine["task"] = None

    def _manual_snapshot(self):
        if self.manual is None:
            return None
        actor = self._manual_actor(self.manual["unit"])
        result = {k: self.manual[k] for k in ("unit", "stopped", "note")}
        result.update(enabled=self.manual["command"].get("enable", False),
                      task=(actor.get("task") or actor.get("test_task") or actor.get("crew_task")
                            or actor.get("machine") or actor.get("light") or ""),
                      type=actor["type"], target=False)
        if actor["type"] == "worker":
            step = self._worker_step(actor)
            result.update(work_step=step, worker_steps=True)
            if actor.get("_sample_phase") == "record" and actor["test_task"]:
                task = self._task(actor["test_task"])
                if task["test_revision"] == self.terrain[task["site"]]["revision"]:
                    result["sample_preview"] = actor.get("_pending_sample")
            if step:
                result.update(target=True, target_x=step["x"], target_z=step["z"], target_radius=step["radius"])
            return result
        if "tool" in actor:
            result["tool_x"], result["tool_y"], result["tool_z"] = self._tool_point(actor)
            task = self._task(actor["task"]) if actor["task"] else None
            if task and task["kind"] == "wall":
                target = self._wall_target(task)
                result.update(target=True, target_x=target[0], target_z=target[1],
                              target_y=self._site(task["site"])["height"], target_kind="pour")
            elif task and task["kind"] in ("excavate", "grade", "compact") and task["status"] in ("assigned", "running"):
                terrain = self.terrain[task["site"]]
                if task["kind"] == "compact" and task["attempts"]:
                    factor = max(0.2, 1.0 - abs(terrain["moisture_pct"] - OPTIMUM_MOISTURE) / 10.0)
                    required = max(COMPACTION_PASSES, math.ceil((DENSITY_TARGET - 88.0) / (2.5 * factor)))
                    unfinished = [i for i in self._terrain_cells(task) if terrain["passes"][i] < required]
                else:
                    unfinished = [i for i in self._terrain_cells(task) if not self._cell_finished(task, i)]
                if unfinished:
                    point = (result["tool_x"], result["tool_z"])
                    index = min(unfinished, key=lambda i: math.dist(point, self._cell_point(task, i)))
                    x, z = self._cell_point(task, index)
                    result.update(target=True, target_x=x, target_z=z, target_kind=task["kind"],
                                  target_radius=0.65 if task["kind"] == "excavate" else 1.0)
            if actor["type"] == "excavator" and (actor["tool"]["load_site"] or task):
                site_id = actor["tool"]["load_site"] or task["site"]
                x, z, radius, _ = self._stockpile(self._site(site_id))
                result.update(stockpile=True, stockpile_x=x, stockpile_z=z, stockpile_radius=radius)
        elif self.manual["unit"] in self.drones and actor.get("task"):
            task = self._task(actor["task"])
            terrain = self.terrain[task["site"]]
            scanned = task["scan_cells"] if task["scan_revision"] == terrain["revision"] else set()
            remaining = [i for i in self._terrain_cells(task) if i not in scanned]
            if remaining:
                index = min(remaining, key=lambda i: math.dist((actor["x"], actor["z"]), self._cell_point(task, i)))
                x, z = self._cell_point(task, index)
                result.update(target=True, target_x=x, target_z=z, target_kind="scan")
        return result

    def _advance(self, now):
        if self.manual and now - self.manual["last_input"] > MANUAL_TIMEOUT:
            self.manual.update(stopped=True, note="Command timeout: RE-ARM or RETURN TO AUTO")
        elapsed = max(0.0, min(now - self.last, 0.5))
        self.last = now
        current = now - elapsed
        while elapsed > 1e-9:
            minutes = self._clock_minutes(current)
            on_shift = SHIFT_START <= minutes < SHIFT_END
            boundary = (SHIFT_END - minutes if on_shift else
                        (SHIFT_START - minutes) % DAY_MINUTES)
            step = min(elapsed, MAX_SIM_STEP / self.speed, max(boundary, 1e-8))
            dt = step * self.speed
            if on_shift:
                self._step(dt)
            else:
                if self.manual:
                    self.manual.update(stopped=True, command={}, note="Off shift until 07:00; RE-ARM at morning")
                for machine in self.machines.values():
                    machine["speed_mps"] = 0.0
                for worker in self.workers:
                    if worker["test_task"]:
                        worker["test_elapsed"] = 0.0
                if self.running:
                    self.elapsed += dt
                    self._step_concrete(dt)
            current += step
            elapsed -= step
        if not self._on_shift(now):
            if self.manual:
                self.manual.update(stopped=True, command={}, note="Off shift until 07:00; RE-ARM at morning")
            for machine in self.machines.values():
                machine["speed_mps"] = 0.0
            for worker in self.workers:
                if worker["test_task"]:
                    worker["test_elapsed"] = 0.0

    def _step(self, dt):
        parking = any(m["task"] is None and m.get("_last_site") and not m.get("_parked")
                      for m in self.machines.values())
        busy_drone = any(d["state"] != "idle" or d["alt"] > 0.0 or d.get("_parking")
                         for d in self.drones.values()) or any(
            t["status"] in ("inspect", "inspecting") for t in self.tasks)
        busy_workers = any(w["state"] != "idle" for w in self.workers) or any(
            m["fault"] > 0 for m in self.machines.values()) or (
            self.elapsed > 0 and any(light["status"] == "pending" for light in self.lights))
        if not (self.running or parking or busy_drone or busy_workers or self.manual):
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
                        machine["_fault_revision"] = machine.get("_fault_revision", 0) + 1
                        self._log("{} random {} fault".format(machine["id"], machine["fault_kind"]))
        self._schedule()
        self._step_concrete(dt)
        self._dispatch_workers()
        for machine in self.machines.values():
            old_x, old_z = machine["x"], machine["z"]
            if self._is_manual(machine["id"]):
                self._step_manual(machine, dt)
            else:
                self._step_machine(machine, dt)
            distance = math.hypot(machine["x"] - old_x, machine["z"] - old_z)
            machine["speed_mps"] = distance / dt
            machine["distance_m"] += distance
        for worker in self.workers:
            if self._is_manual(worker["id"]):
                self._step_manual(worker, dt)
            else:
                self._step_worker(worker, dt)
        self._dispatch_field_tests()
        self._dispatch_crews()
        self._dispatch_lights()
        for drone in self.drones.values():
            if self._is_manual(drone["id"]):
                self._step_manual(drone, dt)
            else:
                self._step_drone(dt, drone)
        self._schedule()
        if self._complete() and self.running:
            self.running = False
            self._log("Job complete in {:.0f}s".format(self.elapsed))

    def _dispatch_workers(self):
        assigned = {w["machine"] for w in self.workers if w["machine"]}
        for machine in self.machines.values():
            if machine["fault"] <= 0 or machine["id"] in assigned:
                continue
            available = [w for w in self.workers if (w["state"] in ("idle", "returning") or w["light"])
                         and not self._is_manual(w["id"])]
            if not available:
                continue
            worker = min(available, key=lambda w: math.hypot(w["x"] - machine["x"], w["z"] - machine["z"]))
            self._release_light_worker(worker)
            worker.update(state="travelling", machine=machine["id"], repair=0.0, goal=None)
            worker["_last_site"] = machine.get("_last_site") or self._nearest_site(machine)
            worker["_park_goal"] = None
            self._log("{} dispatched to {}".format(worker["id"], machine["id"]))

    def _step_worker(self, worker, dt):
        if worker["state"] == "idle":
            return
        if worker["crew_task"]:
            self._step_crew(worker, dt)
            return
        if worker["test_task"]:
            self._step_field_test(worker, dt)
            return
        if worker["light"]:
            self._step_light(worker, dt)
            return
        if worker["state"] == "returning":
            if not self._park(worker, dt):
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

    def _test_indices(self, task):
        terrain = self.terrain[task["site"]]
        cols, rows = terrain["cols"], terrain["rows"]
        indices = [min(rows - 1, int(v * rows)) * cols + min(cols - 1, int(u * cols))
                   for u, v in ((0.25, 0.25), (0.75, 0.25), (0.5, 0.5), (0.25, 0.75), (0.75, 0.75))]
        weakest = min(range(cols * rows), key=lambda i: self._density(terrain, i))
        return list(dict.fromkeys(indices + [weakest]))

    def _dispatch_field_tests(self):
        if not self.running:
            return
        for task in self.tasks:
            if task["kind"] != "compact":
                continue
            if task["status"] == "inspect":
                self._finish_inspection(task)
            if task["status"] != "field_test" or any(w["test_task"] == task["id"] for w in self.workers):
                continue
            idle = [w for w in self.workers if (w["state"] in ("idle", "returning") or w["light"])
                    and not self._is_manual(w["id"])]
            if not idle:
                task["note"] = "waiting for available field technician"
                continue
            worker = min(idle, key=lambda w: math.hypot(w["x"] - task["x"], w["z"] - task["z"]))
            self._release_light_worker(worker)
            worker.update(state="sampling", test_task=task["id"], test_elapsed=0.0,
                          _sample_phase="setup", _pending_sample=None)
            worker["_last_site"] = task["site"]
            worker["_park_goal"] = None
            task["note"] = "{}: density/moisture spot tests".format(worker["id"])
            self._log("{} assigned field tests: {}".format(worker["id"], task["site"]))

    def _field_sample(self, task, index, worker):
        terrain = self.terrain[task["site"]]
        x, z = self._cell_point(task, index)
        relative = self._density(terrain, index)
        moisture = terrain["moisture_pct"]
        valid = math.isfinite(relative) and math.isfinite(moisture)
        relative = relative + self.rng.uniform(-0.15, 0.15) if valid else None
        moisture = moisture + self.rng.uniform(-0.1, 0.1) if valid else None
        passed = valid and relative >= DENSITY_TARGET and abs(moisture - OPTIMUM_MOISTURE) <= MOISTURE_TOLERANCE
        return {"cell": index, "x": x, "z": z, "technician": worker["id"], "sample_time": self.elapsed,
                "terrain_revision": terrain["revision"], "relative_density_pct": relative,
                "dry_density_kg_m3": relative / 100 * LAB_MAX_DRY_DENSITY if valid else None,
                "moisture_pct": moisture, "verdict": "PASS" if passed else "FAIL" if valid else "UNKNOWN",
                "method": "simulated nuclear density gauge (not a real measurement)"}

    def _step_field_test(self, worker, dt, manual=False):
        task = self._task(worker["test_task"])
        terrain = self.terrain[task["site"]]
        if task["test_revision"] != terrain["revision"]:
            task["note"] = "terrain changed: field evidence invalidated"
            self._complete_field_tests(task, stale=True)
            worker.update(state="returning", test_task=None, test_elapsed=0.0)
            return
        index = task["test_indices"][len(task["field_tests"])]
        point = self._cell_point(task, index)
        moving = math.dist((worker["x"], worker["z"]), point) > 0.7 if manual else self._move(worker, point, dt)
        if moving:
            worker["test_elapsed"] = 0.0
            worker["state"] = "sampling"
            return
        worker["state"] = "testing"
        worker["test_elapsed"] += dt
        if worker["test_elapsed"] < FIELD_TEST_SECONDS:
            return
        sample = self._field_sample(task, index, worker)
        if manual:
            worker.update(_sample_phase="record", _pending_sample=sample, test_elapsed=0.0, state="sampling")
            return
        self._record_field_sample(worker, task, sample)

    def _record_field_sample(self, worker, task, sample):
        task["field_tests"].append(sample)
        task["review"]["field_tests"] = [dict(t) for t in task["field_tests"]]
        task["review"]["field_passed"] = sum(t["verdict"] == "PASS" for t in task["field_tests"])
        worker.update(test_elapsed=0.0, _sample_phase="setup", _pending_sample=None)
        task["note"] = "{}: field tests {}/{}".format(worker["id"], len(task["field_tests"]), len(task["test_indices"]))
        if len(task["field_tests"]) == len(task["test_indices"]):
            self._complete_field_tests(task)
            worker.update(state="returning", test_task=None)

    def _complete_field_tests(self, task, stale=False):
        tests = task["field_tests"]
        complete = len(tests) == len(task["test_indices"]) and bool(tests)
        unknown = stale or not complete or any(test["verdict"] == "UNKNOWN"
                  or test["terrain_revision"] != task["test_revision"] for test in tests)
        passed = not unknown and all(test["verdict"] == "PASS" for test in tests)
        self.survey_count += 1
        survey = dict(task["monitor"], id=self.survey_count, sample_time=self.elapsed,
                      verdict="UNKNOWN" if unknown else "PASS" if passed else "FAIL",
                      source="roller + field tests", field_tests=[dict(t) for t in tests],
                      field_required=len(task["test_indices"]), terrain_revision=task["test_revision"],
                      field_passed=sum(t["verdict"] == "PASS" for t in tests))
        self._record_inspection(task, survey, "FIELD")

    def _acceptance_ready(self, site_id):
        steps = [t for t in self.tasks if t["site"] == site_id and t["kind"] in ("excavate", "grade", "compact")]
        if not all(t["status"] == "done" and t["review"] and t["review"]["verdict"] == "PASS" for t in steps):
            return False
        compact = next(t for t in steps if t["kind"] == "compact")
        review = compact["review"]
        tests = review.get("field_tests", [])
        return (review.get("terrain_revision") == self.terrain[site_id]["revision"]
                and len(tests) == review.get("field_required") and bool(tests)
                and all(t["verdict"] == "PASS" and t["terrain_revision"] == review["terrain_revision"] for t in tests))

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
                if task["kind"] == "approve" and not self._acceptance_ready(task["site"]):
                    task["note"] = "waiting for verified field evidence"
                    continue
                task["status"] = "ready"
                if task["kind"] == "approve":
                    task["start"] = self.elapsed
                    task["note"] = "awaiting supervisor approval"
                    self._log("Earthwork evidence verified: awaiting supervisor sign-off")
        if not self.running:
            return
        for task in self.tasks:
            if task["status"] != "ready" or task["kind"] == "approve":
                continue
            if (task["kind"] == "compact" and task["attempts"]
                    and abs(self.terrain[task["site"]]["moisture_pct"] - OPTIMUM_MOISTURE) > MOISTURE_TOLERANCE):
                task["note"] = "moisture out of demo range: condition soil before recompacting"
                continue
            blockers = self._blockers(task)
            task["note"] = "pad not clear: " + ", ".join(blockers) if blockers else ""
            if blockers:
                continue
            work_radius = self._work_radius(task)
            reserved = [other["id"] for other in self.tasks
                        if other["status"] in ("assigned", "running", "inspect", "inspecting", "field_test", "crew", "curing")
                        and math.hypot(task["x"] - other["x"], task["z"] - other["z"])
                        < work_radius + self._work_radius(other) + CLEARANCE]
            if reserved:
                task["note"] = "work zone reserved: " + ", ".join(reserved)
                continue
            if task["kind"] == "wall" and task["phase"] in ("formwork", "reinforcement"):
                task["status"] = "crew"
                if task["start"] < 0:
                    task["start"] = self.elapsed
                task["note"] = "waiting for formwork/rebar worker: " + task["phase"]
                continue
            candidates = [m for m in self.machines.values()
                          if m["type"] == KIND_TO_TYPE[task["kind"]] and m["task"] is None and m["fault"] == 0
                          and m["tool"]["load"] <= 1e-8
                          and not self._is_manual(m["id"])]
            if not candidates:
                continue
            best = min(candidates, key=lambda m: math.hypot(m["x"] - task["x"], m["z"] - task["z"]) / self._eff(m))
            best["task"] = task["id"]
            best["_last_site"] = task["site"]
            best["_park_goal"] = None
            best["_parked"] = False
            task["machine"] = best["id"]
            task["status"] = "assigned"
            if task["start"] < 0:
                task["start"] = self.elapsed
            self._log("{} -> {}".format(best["id"], task["name"]))

    def _step_machine(self, machine, dt):
        if machine["fault"] > 0:
            machine["blocked_by"] = "awaiting repair"
            return
        if machine["type"] == "excavator" and machine["tool"]["load"] > 1e-8:
            if self.running:
                self._unload_carried_soil(machine, dt)
            return
        if machine["task"] is None:
            self._park(machine, dt)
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
        if task["kind"] == "excavate":
            machine["yaw"] = (self._site(task["site"])["rotation"]
                              + (90 if task["part"] == "exc-west" else 270)) % 360
        if task["kind"] in ("excavate", "grade", "compact"):
            self._work_terrain(task, machine, dt)
        elif task["kind"] == "wall":
            self._pour_concrete(task, machine, dt * self._eff(machine))
            return
        else:
            duration = task["duration"] * (REWORK_FRACTION if task["attempts"] else 1.0)
            task["progress"] = min(1.0, task["progress"] + dt / duration * self._eff(machine))
        if task["progress"] >= 1.0 - 1e-9:
            task["progress"] = 1.0
            task["status"] = "inspect"
            task["finished"] = self.elapsed
            self._log("{} finished {}: {} queued".format(machine["id"], task["name"],
                      "roller review" if task["kind"] == "compact" else "surface inspection"))

    def _unload_carried_soil(self, machine, dt):
        tool = machine["tool"]
        site = self._site(tool["load_site"])
        x, z, radius, _ = self._stockpile(site)
        goal = machine.get("_unload_goal")
        if goal is None:
            distance = radius + TRAVEL_RADIUS[machine["type"]] + CLEARANCE + 0.5
            candidates = [(x + distance * math.cos(2 * math.pi * i / ROUTE_SAMPLES),
                           z + distance * math.sin(2 * math.pi * i / ROUTE_SAMPLES))
                          for i in range(ROUTE_SAMPLES)]
            candidates.sort(key=lambda point: math.dist((machine["x"], machine["z"]), point))
            for point in candidates:
                if max(abs(point[0]), abs(point[1])) > FIELD_HALF - TRAVEL_RADIUS[machine["type"]]:
                    continue
                if self._route(machine, point)[0] is not None:
                    goal = machine["_unload_goal"] = point
                    break
            if goal is None:
                machine["blocked_by"] = "stockpile access obstructed"
                return
        if self._move(machine, goal, dt):
            if machine["blocked_by"]:
                machine["_unload_goal"] = None
            return
        machine["yaw"] = math.degrees(math.atan2(x - machine["x"], z - machine["z"])) % 360
        self.terrain[site["id"]]["stockpile_m3"] += tool["load"]
        tool.update(load=0.0, load_site="")
        machine["_unload_goal"] = None
        self._log(machine["id"] + " unloaded carried soil at " + site["id"])

    def _terrain_cells(self, task):
        site, terrain = self._site(task["site"]), self.terrain[task["site"]]
        x0, z0, x1, z1 = self._region(task)
        cells = []
        for row in range(terrain["rows"]):
            columns = range(terrain["cols"]) if row % 2 == 0 else range(terrain["cols"] - 1, -1, -1)
            for col in columns:
                x = site["x"] - site["width"] / 2 + (col + 0.5) * site["width"] / terrain["cols"]
                z = site["z"] - site["length"] / 2 + (row + 0.5) * site["length"] / terrain["rows"]
                if x0 <= x <= x1 and z0 <= z <= z1:
                    cells.append(row * terrain["cols"] + col)
        return cells

    def _cell_point(self, task, index):
        site, terrain = self._site(task["site"]), self.terrain[task["site"]]
        x = site["x"] - site["width"] / 2 + (index % terrain["cols"] + 0.5) * site["width"] / terrain["cols"]
        z = site["z"] - site["length"] / 2 + (index // terrain["cols"] + 0.5) * site["length"] / terrain["rows"]
        return rotate_point(site, x, z)

    @staticmethod
    def _density(terrain, index):
        moisture_factor = max(0.2, 1.0 - abs(terrain["moisture_pct"] - OPTIMUM_MOISTURE) / 10.0)
        return min(100.0, 88.0 + terrain["passes"][index] * 2.5 * moisture_factor)

    def _cell_error(self, task, index):
        terrain = self.terrain[task["site"]]
        if task["kind"] == "compact":
            return max(0.0, DENSITY_TARGET - self._density(terrain, index)) * 10.0
        return (terrain["elevations"][index] - PAD_ELEVATION) * 1000.0

    def _cell_finished(self, task, index):
        terrain = self.terrain[task["site"]]
        if task["kind"] == "excavate":
            return terrain["excavated"][index]
        if task["kind"] == "grade":
            return terrain["graded"][index]
        return terrain["passes"][index] >= COMPACTION_PASSES

    def _set_elevation(self, terrain, site, index, elevation):
        if not math.isfinite(elevation) or not math.isfinite(terrain["elevations"][index]):
            raise ValueError("Invalid terrain elevation")
        volume = (terrain["elevations"][index] - elevation) * site["width"] * site["length"] / (
            terrain["cols"] * terrain["rows"])
        if volume < 0 and terrain["stockpile_m3"] + volume < -1e-8:
            return False
        terrain["stockpile_m3"] = max(0.0, terrain["stockpile_m3"] + volume)
        terrain["cut_m3"] += max(0.0, volume)
        terrain["fill_m3"] += max(0.0, -volume)
        terrain["elevations"][index] = elevation
        return True

    @staticmethod
    def _stockpile(site):
        point = rotate_point(site, site["x"] + site["width"] / 2 + 6.0,
                             site["z"] + site["length"] / 2 + 6.0)
        # Reserve the final pile envelope before soil starts accumulating.
        radius = (site["width"] * site["length"] * 0.96 * 3 / math.pi) ** (1 / 3)
        return point[0], point[1], radius, site["id"] + " stockpile"

    def _work_terrain(self, task, machine, dt):
        terrain, site = self.terrain[task["site"]], self._site(task["site"])
        if (task["kind"] == "compact" and task["attempts"]
                and abs(terrain["moisture_pct"] - OPTIMUM_MOISTURE) > MOISTURE_TOLERANCE):
            task["note"] = "moisture out of demo range: condition soil before recompacting"
            task["status"] = "assigned"
            return
        cells = self._terrain_cells(task)
        if task["work_queue"] is None:
            selected = cells
            if task["attempts"] or task.get("manual_work"):
                selected = [i for i in cells if not self._cell_finished(task, i)
                            or abs(self._cell_error(task, i)) > QUALITY[task["kind"]][1] * 0.8]
            repeats = COMPACTION_PASSES if task["kind"] == "compact" and not task["attempts"] else 1
            task["work_queue"] = selected * repeats
            if task["kind"] == "compact" and (task["attempts"] or task.get("manual_work")):
                moisture_factor = max(0.2, 1.0 - abs(terrain["moisture_pct"] - 12.0) / 10.0)
                required = max(COMPACTION_PASSES, math.ceil((DENSITY_TARGET - 88.0) / (2.5 * moisture_factor)))
                task["work_queue"] = [i for visit in range(required) for i in selected
                                      if visit < required - terrain["passes"][i]]
            task["work_cursor"] = 0
            task["work_credit"] = 0.0
        queue = task["work_queue"]
        total_visits = len(cells) * (COMPACTION_PASSES if task["kind"] == "compact" else 1)
        task["work_credit"] += dt * total_visits / task["duration"] * self._eff(machine)
        while task["work_credit"] >= 1 and task["work_cursor"] < len(queue):
            index = queue[task["work_cursor"]]
            task["work_x"], task["work_z"] = self._cell_point(task, index)
            if task["kind"] in ("excavate", "grade"):
                roughness = 0.06 * math.sin(index * 1.7) if task["kind"] == "excavate" else 0.0
                if not self._set_elevation(terrain, site, index, PAD_ELEVATION + roughness):
                    task["note"] = "waiting for stockpile fill material"
                    break
                terrain["excavated" if task["kind"] == "excavate" else "graded"][index] = True
            else:
                terrain["passes"][index] += 1
            terrain["revision"] += 1
            task["work_cursor"] += 1
            task["work_credit"] -= 1
        task["progress"] = (self._terrain_progress(task) if task.get("manual_work") and task["work_cursor"] < len(queue)
                            else task["work_cursor"] / len(queue) if queue else 1.0)

    def _inject_terrain_defect(self, task):
        terrain, site = self.terrain[task["site"]], self._site(task["site"])
        cells = self._terrain_cells(task)
        # Leave a real unfinished strip, rather than changing the inspection verdict.
        count = max(1, math.ceil(len(cells) * 0.16))
        for index in cells[-count:]:
            if task["kind"] == "compact":
                terrain["passes"][index] = 0
            else:
                self._set_elevation(terrain, site, index, PAD_ELEVATION + 0.3)
                terrain["excavated" if task["kind"] == "excavate" else "graded"][index] = False
        terrain["revision"] += 1

    def _step_light(self, worker, dt, manual=False, working=True):
        light = next(item for item in self.lights if item["id"] == worker["light"])
        point = (light["x"], light["z"])
        moving = math.dist((worker["x"], worker["z"]), point) > 0.6 if manual else self._move(worker, point, dt, speed_scale=2)
        worker["state"] = "light_travel" if moving else "deploying_light" if working else "light_wait"
        if moving or not working:
            return
        light["progress"] = min(1.0, light["progress"] + dt / LIGHT_DEPLOY_SECONDS)
        if light["progress"] >= 1.0:
            light.update(status="deployed", worker="")
            worker.update(light="", state="returning")
            worker["_last_site"] = self._nearest_site(worker)
            worker["_park_goal"] = None
            self._log("{} erected {}".format(worker["id"], light["id"]))

    def _release_light_worker(self, worker):
        if worker["light"]:
            light = next(item for item in self.lights if item["id"] == worker["light"])
            light.update(worker="", status="pending")
            worker["light"] = ""

    def _dispatch_lights(self):
        if not self.running and self.elapsed <= 0:
            return
        for light in self.lights:
            if light["status"] != "pending":
                continue
            available = [w for w in self.workers if w["state"] in ("idle", "returning") and not self._is_manual(w["id"])]
            if not available:
                break
            worker = min(available, key=lambda w: math.dist((w["x"], w["z"]), (light["x"], light["z"])))
            worker.update(light=light["id"], state="light_travel")
            worker["_park_goal"] = None
            light.update(worker=worker["id"], status="deploying")
            self._log("{} deploying {}".format(worker["id"], light["id"]))

    def _step_drone(self, dt, drone=None):
        drone = self.drone if drone is None else drone
        if drone["state"] == "idle" or drone["task"] is None:
            queue = self._drone_queue(drone)
            if queue and self.running:
                queue[0]["status"] = "inspecting"
                drone["task"] = queue[0]["id"]
                drone["_last_site"] = queue[0]["site"]
                drone["_parking"] = False
                drone["state"] = "flying"
                drone["scan"] = 0.0
                self._log("{} launched to inspect {}".format(drone["id"], queue[0]["name"]))
            else:
                drone["state"] = "idle"
                site_id = drone.get("_last_site")
                if site_id:
                    point = self._drone_parking_point(drone, self._site(site_id))
                    if point is None:
                        drone["_parking"] = True
                        if not drone.get("blocked_by"):
                            self._log("{} waiting for a clear landing area".format(drone["id"]))
                        drone["blocked_by"] = "no clear drone landing area"
                        return
                    drone["blocked_by"] = ""
                    far = math.dist((drone["x"], drone["z"]), point) > 0.3
                    drone["_parking"] = self._fly(point, max(8.0, drone["alt"]) if far else 0.0, dt, drone)
                else:
                    drone["_parking"] = False
                    self._fly((drone["x"], drone["z"]), 0.0, dt, drone)
                return
        x0, z0, x1, z1 = self._region(self._task(drone["task"]))
        if drone["state"] == "flying":
            site = self._site(self._task(drone["task"])["site"])
            center = rotate_point(site, (x0 + x1) / 2.0, (z0 + z1) / 2.0)
            arrived = not self._fly(center, DRONE_ALTITUDE, dt, drone)
            if arrived:
                drone["state"] = "scanning"
        elif drone["state"] == "scanning":
            drone["scan"] += dt / SCAN_SECONDS
            if drone["scan"] >= 1.0:
                self._finish_inspection(self._task(drone["task"]), drone["id"])
                drone["_parking"] = True
                drone["task"] = None
                drone["state"] = "idle"
                drone["scan"] = 0.0

    def _drone_parking_point(self, drone, site):
        candidates = []
        for side in (-1, 1):
            for axis in (0, 1):
                for fraction, offset in ((f, o) for f in (-0.5, 0, 0.5) for o in (14, 18, 22)):
                    x = site["x"] + (side * (site["width"] / 2 + offset) if axis == 0 else fraction * site["width"] / 2)
                    z = site["z"] + (fraction * site["length"] / 2 if axis == 0 else side * (site["length"] / 2 + offset))
                    point = rotate_point(site, x, z)
                    if max(abs(point[0]), abs(point[1])) > FIELD_HALF - 1:
                        continue
                    if any(math.dist(point, (actor["x"], actor["z"])) < self._radius(actor) + 1 + CLEARANCE
                           for actor in list(self.machines.values()) + self.workers):
                        continue
                    if any(other is not drone and other["alt"] < 2 and
                           math.dist(point, (other["x"], other["z"])) < 2 for other in self.drones.values()):
                        continue
                    if any(math.dist(point, (x, z)) < radius + 1 + CLEARANCE
                           for x, z, radius, _ in (self._stockpile(s) for s in self.sites)):
                        continue
                    if any(math.dist(point, (t["x"], t["z"])) < self._work_radius(t) + 1
                           for t in self.tasks if t["kind"] in ("compact", "wall") and t["status"] != "done"):
                        continue
                    local = [(s, rotate_point(s, *point, inverse=True)) for s in self.sites]
                    if any(abs(p[0] - s["x"]) < s["width"] / 2 + 1
                           and abs(p[1] - s["z"]) < s["length"] / 2 + 1 for s, p in local):
                        continue
                    candidates.append(point)
        return min(candidates, key=lambda p: math.dist((drone["x"], drone["z"]), p)) if candidates else None

    def _fly(self, point, altitude, dt, drone=None):
        """Moves the drone toward a point and altitude; returns True while still en route."""
        drone = self.drone if drone is None else drone
        dx, dz = point[0] - drone["x"], point[1] - drone["z"]
        distance = math.hypot(dx, dz)
        step = min(distance, DRONE_SPEED * dt)
        if distance > 1e-6:
            drone["yaw"] = math.degrees(math.atan2(dx, dz)) % 360
            drone["x"] += dx / distance * step
            drone["z"] += dz / distance * step
        climb = min(abs(altitude - drone["alt"]), 6.0 * dt)
        drone["alt"] += climb if altitude > drone["alt"] else -climb
        return distance > 0.3 or abs(altitude - drone["alt"]) > 0.05

    def _finish_inspection(self, task, drone_id=None):
        machine = self.machines[task["machine"]]
        survey = self._as_built(task, machine)
        if task["kind"] == "compact" and survey["verdict"] == "PASS":
            task["monitor"] = survey
            task["field_tests"] = []
            task["test_indices"] = self._test_indices(task)
            task["test_revision"] = self.terrain[task["site"]]["revision"]
            task["status"] = "field_test"
            task["review"] = dict({k: v for k, v in survey.items() if k != "cells"}, verdict="PENDING",
                                  field_tests=[], field_required=len(task["test_indices"]),
                                  terrain_revision=task["test_revision"])
            if machine["task"] == task["id"]:
                machine["task"] = None
            task["note"] = "roller coverage checked; awaiting field density/moisture tests"
            self._log("{} roller review complete; field tests required".format(task["site"]))
            return
        if task["kind"] != "compact":
            drone_id = drone_id or next(ident for ident, role in DRONE_ROLES.items() if role[2] == task["kind"])
            survey.update(drone=drone_id, source=DRONE_ROLES[drone_id][1] + " (terrain-derived demo)")
        self._record_inspection(task, survey, "ROLLER" if task["kind"] == "compact" else drone_id)

    def _record_inspection(self, task, survey, source):
        machine = self.machines[task["machine"]]
        self.survey = survey
        task["review"] = {key: value for key, value in survey.items() if key != "cells"}
        passed = survey["verdict"] == "PASS"
        self._log("{}: {} - {}".format(source, task["name"], survey["verdict"]))
        if passed:
            task["status"] = "done"
            task["end"] = self.elapsed
            if machine["task"] == task["id"]:
                machine["task"] = None
        else:
            task["attempts"] += 1
            task["progress"] = 0.0
            task["work_queue"] = None
            task["status"] = "assigned" if machine["task"] == task["id"] else "ready"
            if task["status"] == "ready":
                task["machine"] = None
            self._log("{} targeted rework: {}".format(machine["id"], task["name"]))

    def _as_built(self, task, machine):
        if task["kind"] not in ("excavate", "grade", "compact"):
            raise ValueError("Surface survey is not a concrete inspection")
        defect = self.force_defect or (task["attempts"] == 0 and self.rng.random() < DEFECT_CHANCE)
        self.force_defect = False
        if defect:
            self._inject_terrain_defect(task)
        return self._terrain_survey(task, machine, defect)

    def _terrain_survey(self, task, machine, defect):
        terrain = self.terrain[task["site"]]
        indices = self._terrain_cells(task)
        tolerance = QUALITY[task["kind"]][1]
        values = [-9999] * len(terrain["elevations"])
        good, measured, covered, total_abs, max_abs = 0, 0, 0, 0.0, 0.0
        for index in indices:
            error = (max(0, COMPACTION_PASSES - terrain["passes"][index]) if task["kind"] == "compact"
                     else self._cell_error(task, index))
            if not math.isfinite(error):
                continue
            # Bounded simulated measurement noise; terrain/density is the source of truth.
            if task["kind"] != "compact":
                error += self.rng.uniform(-QUALITY[task["kind"]][0] * 0.2, QUALITY[task["kind"]][0] * 0.2)
            finished = self._cell_finished(task, index)
            covered += finished
            good += finished and abs(error) <= (0 if task["kind"] == "compact" else tolerance)
            measured += 1
            total_abs += abs(error)
            max_abs = max(max_abs, abs(error))
            values[index] = int(round(error))
        self.survey_count += 1
        within = good / len(indices)
        verdict = "UNKNOWN" if measured != len(indices) else (
            "PASS" if within >= PASS_FRACTION and covered == len(indices) else "FAIL")
        survey = {
            "id": self.survey_count, "task": task["id"], "site": task["site"], "name": task["name"],
            "attempt": task["attempts"] + 1, "machine": machine.get("id", ""), "sample_time": self.elapsed,
            "unit": "missing passes" if task["kind"] == "compact" else QUALITY[task["kind"]][3],
            "tolerance": 0 if task["kind"] == "compact" else tolerance,
            "cols": terrain["cols"], "rows": terrain["rows"], "cells": values,
            "within": within, "verdict": verdict, "defect": defect, "samples": len(indices),
            "in_tolerance": good, "mean_abs": total_abs / measured if measured else 0.0, "max_abs": max_abs,
            "coverage": covered / len(indices), "measurement_coverage": measured / len(indices),
            "source": "UAV surface + RTK checks" if task["kind"] != "compact" else "roller coverage",
        }
        survey["checkpoints"] = []
        if task["kind"] != "compact":
            for n in range(5):
                index = indices[min(len(indices) - 1, (2 * n + 1) * len(indices) // 10)]
                error = self._cell_error(task, index)
                valid = math.isfinite(error)
                error = error + self.rng.uniform(-2.0, 2.0) if valid else None
                x, z = self._cell_point(task, index)
                result = "UNKNOWN" if not valid else "PASS" if abs(error) <= tolerance else "FAIL"
                survey["checkpoints"].append({"x": x, "z": z, "error_mm": error, "verdict": result,
                                              "method": "simulated RTK rover", "sample_time": self.elapsed})
            if any(c["verdict"] == "UNKNOWN" for c in survey["checkpoints"]):
                survey["verdict"] = "UNKNOWN"
            elif any(c["verdict"] == "FAIL" for c in survey["checkpoints"]):
                survey["verdict"] = "FAIL"
        return survey

    def _handoff(self, site):
        compact = self._task(site["id"] + "/compact")
        signoff = self._task(site["id"] + "/signoff")
        accepted = self._acceptance_ready(site["id"])
        return {"site": site["id"], "status": "ACCEPTED" if accepted and signoff["status"] == "done"
                else "AWAITING SUPERVISOR" if accepted else "EVIDENCE REQUIRED",
                "terrain_revision": self.terrain[site["id"]]["revision"],
                "field_tests": len(compact["review"].get("field_tests", [])) if compact["review"] else 0,
                "approved_at": signoff["end"], "simulation_only": True}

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

    def _obstacles(self, machine):
        obstacles = [(other["x"], other["z"],
                      TRAVEL_RADIUS[machine["type"]] + self._radius(other) + CLEARANCE, other["id"])
                     for other in list(self.machines.values()) + self.workers if other is not machine]
        obstacles += [(x, z, radius + TRAVEL_RADIUS[machine["type"]] + CLEARANCE, ident)
                      for x, z, radius, ident in (self._stockpile(site) for site in self.sites)]
        radius = TRAVEL_RADIUS[machine["type"]] + CLEARANCE
        buildings = [(s["x"] - s["width"] / 2 - radius, s["z"] - s["length"] / 2 - radius,
                      s["x"] + s["width"] / 2 + radius, s["z"] + s["length"] / 2 + radius,
                      s["id"], s.get("rotation", 0.0))
                     for s in self.sites if any(t["site"] == s["id"] and t["kind"] == "wall"
                         and (t["progress"] > 0 or t["attempts"] > 0 or t["status"] in
                              ("crew", "assigned", "running", "inspect", "inspecting", "done")) for t in self.tasks)]
        return obstacles, buildings

    def _route(self, machine, point):
        start = (machine["x"], machine["z"])
        obstacles, buildings = self._obstacles(machine)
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

    def _nearest_site(self, actor):
        if not self.sites:
            return ""
        def distance(site):
            x, z = rotate_point(site, actor["x"], actor["z"], inverse=True)
            return math.hypot(max(0, abs(x - site["x"]) - site["width"] / 2),
                              max(0, abs(z - site["z"]) - site["length"] / 2))
        return min(self.sites, key=distance)["id"]

    def _park(self, actor, dt):
        site_id = actor.get("_last_site")
        if not site_id and actor["type"] == "worker":
            site_id = self._nearest_site(actor)
        if not site_id:
            actor["_parked"] = True
            return False
        goal = actor.get("_park_goal")
        if goal is None:
            site = self._site(site_id)
            radius = self._radius(actor)
            obstacles, buildings = self._obstacles(actor)
            candidates = []
            for side in range(4):
                for fraction in (-0.75, -0.25, 0.25, 0.75):
                    for distance in (9.0, 13.0, 18.0):
                        if side < 2:
                            x = site["x"] + (site["width"] / 2 + distance + radius) * (1 if side == 0 else -1)
                            z = site["z"] + fraction * site["length"] / 2
                        else:
                            x = site["x"] + fraction * site["width"] / 2
                            z = site["z"] + (site["length"] / 2 + distance + radius) * (1 if side == 2 else -1)
                        point = rotate_point(site, x, z)
                        if max(abs(point[0]), abs(point[1])) > FIELD_HALF - radius:
                            continue
                        if not self._segment_clear(point, point, obstacles, buildings):
                            continue
                        if any(math.dist(point, (t["x"], t["z"])) < self._work_radius(t) + radius + CLEARANCE
                               for t in self.tasks if t["kind"] in ("compact", "wall") and t["status"] != "done"):
                            continue
                        candidates.append(point)
            candidates.sort(key=lambda p: math.dist((actor["x"], actor["z"]), p))
            for point in candidates:
                waypoint, _ = self._route(actor, point)
                if waypoint is not None:
                    goal = point
                    actor["_park_goal"] = point
                    break
            if goal is None:
                actor["blocked_by"] = "no clear site parking"
                return True
        if self._move(actor, goal, dt):
            if actor["blocked_by"]:
                actor["_park_goal"] = None
            return True
        actor["_parked"] = True
        return False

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
        if not self._on_shift(self.clock()):
            return "off_shift"
        if self._is_manual(machine["id"]):
            return "manual"
        if machine["blocked_by"]:
            return "blocked"
        if machine["type"] == "excavator" and machine["tool"]["load"] > 1e-8:
            return "unloading" if self.running else "waiting"
        if machine["task"] is None:
            return "returning" if machine.get("_last_site") and not machine.get("_parked") else "idle"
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

    def _drone_snapshot(self, drone=None):
        drone = self.drone if drone is None else drone
        role, sensors, kind, _ = DRONE_ROLES[drone["id"]]
        footprint = self._region(self._task(drone["task"])) if drone["task"] else (0.0, 0.0, 0.0, 0.0)
        return {"id": drone["id"], "role": role, "sensors": sensors, "inspection_kind": kind,
                "x": drone["x"], "z": drone["z"], "alt": drone["alt"], "yaw": drone["yaw"],
                "gimbal": drone["gimbal"], "scan": drone["scan"],
                "state": "manual" if self._is_manual(drone["id"]) else
                         "blocked" if drone.get("blocked_by") else
                         "returning" if drone["state"] == "idle" and drone.get("_parking") else drone["state"],
                "blocked_by": drone.get("blocked_by", ""),
                "task": drone["task"] or "", "x0": footprint[0], "z0": footprint[1],
                "x1": footprint[2], "z1": footprint[3]}

    def _snapshot(self):
        self.revision += 1
        done = sum(1 for t in self.tasks if t["status"] == "done")
        return {
            "session": self.session, "revision": self.revision, "schema": 12, "max_sites": MAX_SITES,
            "clock_minutes": self._clock_minutes(self.clock()), "work_shift": self._on_shift(self.clock()),
            "manual": self._manual_snapshot(),
            "running": self.running, "complete": self._complete(), "elapsed": self.elapsed, "speed": self.speed,
            "random_faults": self.random_faults,
            "done": done, "total": len(self.tasks), "reassignments": self.reassignments,
            "sites": [dict(s) for s in self.sites],
            "handoffs": [self._handoff(site) for site in self.sites],
            "acceptance_profile": {"name": "DEMO ONLY", "relative_density_min_pct": DENSITY_TARGET,
                                   "lab_max_dry_density_kg_m3": LAB_MAX_DRY_DENSITY,
                                   "optimum_moisture_pct": OPTIMUM_MOISTURE,
                                   "moisture_tolerance_pct": MOISTURE_TOLERANCE,
                                   "roller_passes_min": COMPACTION_PASSES},
            "terrain": [dict(t, elevations=list(t["elevations"]), passes=list(t["passes"]),
                             excavated=None, graded=None) for t in self.terrain.values()],
            "events": list(self.events),
            "workers": [dict({k: v for k, v in w.items() if not k.startswith("_")},
                             home=None, machine=w["machine"] or "",
                             sample_phase=w.get("_sample_phase", "") if w["test_task"] else "") for w in self.workers],
            "machines": [dict({k: v for k, v in m.items() if not k.startswith("_")},
                              y=self._ground_height(m["x"], m["z"]),
                              home=None, task=m["task"] or "", status=self._machine_status(m), eff=self._eff(m),
                              telemetry=self._telemetry(m), label=MACHINE_TYPES[m["type"]][0]) for m in self.machines.values()],
            "tasks": [dict({k: v for k, v in t.items() if k not in ("work_queue", "work_credit", "monitor",
                                                                "test_indices", "test_revision", "field_tests", "scan_cells",
                                                                "scan_revision")},
                           machine=t["machine"] or "",
                           concrete_m3=(sum(t["poured_sections"]) / CONCRETE_SECTIONS
                                        * (self._site(t["site"])["width"] if t["part"] in ("wall-north", "wall-south")
                                           else self._site(t["site"])["length"]) * self._site(t["site"])["height"]
                                        * CONCRETE_THICKNESS if t["kind"] == "wall" else 0.0),
                           shown=1.0 if t["kind"] != "wall" and (t["attempts"]
                                   or t["status"] in ("inspect", "inspecting", "done")) else t["progress"])
                      for t in self.tasks],
            "drone": self._drone_snapshot(),
            "drones": [self._drone_snapshot(drone) for drone in self.drones.values()],
            "lights": [dict(light) for light in self.lights],
            "survey": self.survey or {"id": 0, "task": "", "site": "", "name": "", "attempt": 0, "unit": "", "tolerance": 0.0,
                                      "cols": 0, "rows": 0, "cells": [], "within": 1.0, "verdict": "", "defect": False},
        }
