import math
import unittest

from fleet import CLEARANCE, COMPACTION_PASSES, FLEET, PAD_ELEVATION, TRAVEL_RADIUS, Fleet


class Clock:
    def __init__(self):
        self.now = 0.0

    def __call__(self):
        return self.now


def run(fleet, clock, seconds, step=0.25, approve=True):
    for _ in range(int(seconds / step)):
        clock.now += step
        state = fleet.state()
        if approve:
            for task in state["tasks"]:
                if task["part"] == "signoff" and task["status"] == "ready":
                    fleet.job({"action": "approve", "site": task["site"]})


class FleetTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.fleet = Fleet(self.clock)
        self.fleet.plan({"action": "add", "x": 0, "z": 0, "width": 12, "length": 8, "height": 2.4})

    def tasks(self):
        return {t["part"]: t for t in self.fleet.state()["tasks"]}

    def test_nothing_runs_until_started(self):
        run(self.fleet, self.clock, 5)
        self.assertTrue(all(t["status"] in ("pending", "ready") for t in self.tasks().values()))

    def test_dependencies_are_respected(self):
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 2)
        tasks = self.tasks()
        self.assertNotEqual(tasks["exc-west"]["status"], "pending")
        self.assertEqual(tasks["grade-west"]["status"], "pending")
        self.assertEqual(tasks["wall-north"]["status"], "pending")

    def test_job_completes_in_order(self):
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 600)
        state = self.fleet.state()
        self.assertTrue(state["complete"])
        tasks = self.tasks()
        self.assertLessEqual(tasks["exc-west"]["end"], tasks["grade-west"]["start"] + 1e-6)
        self.assertLessEqual(tasks["compact"]["end"], tasks["wall-north"]["start"] + 1e-6)

    def test_breakdown_reassigns_and_keeps_progress(self):
        self.fleet.job({"action": "start"})
        for _ in range(120):
            run(self.fleet, self.clock, 0.25)
            task = self.tasks()["exc-west"]
            if task["progress"] > 0:
                break
        broken = task["machine"]
        progress = task["progress"]
        self.assertGreater(progress, 0.0)
        self.fleet.fault({"machine": broken, "severity": 1.0})
        run(self.fleet, self.clock, 1)
        moved = self.tasks()["exc-west"]
        self.assertNotEqual(moved["machine"], broken)
        self.assertGreaterEqual(moved["progress"], progress)
        self.assertEqual(self.fleet.state()["reassignments"], 1)
        run(self.fleet, self.clock, 600)
        self.assertTrue(self.fleet.state()["complete"])

    def test_sole_machine_failure_blocks_task_until_recovered(self):
        self.fleet.job({"action": "start"})
        self.fleet.fault({"machine": "RL-1", "severity": 1.0})
        run(self.fleet, self.clock, 60)
        self.assertNotEqual(self.tasks()["compact"]["status"], "done")
        self.fleet.fault({"machine": "RL-1", "severity": 0.0})
        run(self.fleet, self.clock, 600)
        self.assertTrue(self.fleet.state()["complete"])

    def test_degraded_machine_stops_for_repair(self):
        self.fleet.job({"action": "start"})
        self.fleet.fault({"machine": "EX-1", "severity": 0.6})
        self.fleet.fault({"machine": "EX-2", "severity": 0.6})
        run(self.fleet, self.clock, 1)
        self.assertTrue(all(m["status"] == "faulted" and m["telemetry"]["speed_mps"] == 0
                            for m in self.fleet.state()["machines"] if m["type"] == "excavator"))
        run(self.fleet, self.clock, 140)
        self.assertTrue(all(m["fault"] == 0 for m in self.fleet.state()["machines"] if m["type"] == "excavator"))

    def test_worker_repairs_comms_and_queues_six_faults(self):
        state = self.fleet.state()
        for machine in state["machines"]:
            self.fleet.fault({"machine": machine["id"], "severity": 1, "kind": "comms"})
        run(self.fleet, self.clock, 1, approve=False)
        state = self.fleet.state()
        self.assertEqual(len(state["workers"]), 5)
        self.assertTrue(all(m["status"] == "broken" and m["fault_kind"] == "comms" for m in state["machines"]))
        self.assertEqual(len({w["machine"] for w in state["workers"] if w["machine"]}), 5)
        run(self.fleet, self.clock, 300, approve=False)
        self.assertTrue(all(m["fault"] == 0 for m in self.fleet.state()["machines"]))

    def test_random_faults_are_optional_and_repaired(self):
        self.assertFalse(self.fleet.state()["random_faults"])
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "random_faults", "enabled": 1})
        self.fleet.job({"action": "random_faults", "enabled": True})
        self.fleet.job({"action": "start"})
        class ForcedFault:
            def random(self):
                return 0.0
            def choice(self, values):
                return "comms"
        self.fleet.fault_rng = ForcedFault()
        run(self.fleet, self.clock, 0.25, approve=False)
        self.fleet.job({"action": "random_faults", "enabled": False})
        self.assertTrue(all(m["fault_kind"] == "comms" for m in self.fleet.state()["machines"]))
        run(self.fleet, self.clock, 300, approve=False)
        self.assertTrue(all(m["fault"] == 0 for m in self.fleet.state()["machines"]))

    def test_worker_and_machine_clearance_during_repair(self):
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 4, approve=False)
        machine = next(m for m in self.fleet.state()["machines"] if m["task"])
        self.fleet.fault({"machine": machine["id"], "severity": 0.5})
        stopped = (self.fleet.machines[machine["id"]]["x"], self.fleet.machines[machine["id"]]["z"])
        self.fleet.job({"action": "speed", "speed": 4})
        seen_repair = [False]
        original_step = self.fleet._step

        def checked_step(dt):
            original_step(dt)
            faulted = self.fleet.machines[machine["id"]]
            if faulted["fault"]:
                self.assertEqual((faulted["x"], faulted["z"]), stopped)
            seen_repair[0] |= any(w["state"] == "repairing" for w in self.fleet.workers)
            actors = list(self.fleet.machines.values()) + self.fleet.workers
            for i, a in enumerate(actors):
                for b in actors[i + 1:]:
                    self.assertGreaterEqual(math.dist((a["x"], a["z"]), (b["x"], b["z"])) + 1e-6,
                                            self.fleet._radius(a) + self.fleet._radius(b) + CLEARANCE)

        self.fleet._step = checked_step
        for _ in range(200):
            self.clock.now += 0.25
            self.fleet.state()
            if seen_repair[0] and not self.fleet.machines[machine["id"]]["fault"]:
                break
        self.assertTrue(seen_repair[0])
        self.assertEqual(self.fleet.machines[machine["id"]]["fault"], 0)

    def test_idle_machines_park_near_site_and_pad_clears_before_walls(self):
        self.fleet.job({"action": "start"})
        walls_started_with_machines_inside = False
        for _ in range(2600):
            self.clock.now += 0.25
            state = self.fleet.state()
            if any(t["part"] == "signoff" and t["status"] == "ready" for t in state["tasks"]):
                self.fleet.job({"action": "approve"})
            walls = [t for t in state["tasks"] if t["kind"] == "wall" and t["status"] in ("assigned", "running")]
            if walls and any(abs(m["x"]) < 7 and abs(m["z"]) < 5 and "/wall-" not in m["task"]
                             for m in state["machines"]):
                walls_started_with_machines_inside = True
        self.assertFalse(walls_started_with_machines_inside)
        state = self.fleet.state()
        self.assertTrue(state["complete"])
        self.assertTrue(all(m["status"] == "idle" for m in state["machines"]))
        self.assertTrue(any(math.dist((m["x"], m["z"]), (x, z)) > 1
                            for m in state["machines"] for ident, _, x, z in FLEET if m["id"] == ident))
        wall = self.fleet._task("S1/wall-north")
        self.assertFalse(self.fleet._blockers(wall))

    def test_routes_around_a_stationary_machine_without_crossing_its_clearance(self):
        fleet = self.fleet
        mover, obstacle = fleet.machines["EX-1"], fleet.machines["EX-2"]
        fleet.machines = {m["id"]: m for m in (mover, obstacle)}
        mover["x"], mover["z"] = -10.0, 0.0
        obstacle["x"], obstacle["z"] = 0.0, 0.0
        clearance = TRAVEL_RADIUS[mover["type"]] + fleet._radius(obstacle) + CLEARANCE
        max_detour = 0.0
        for _ in range(100):
            before = (mover["x"], mover["z"])
            travelling = fleet._move(mover, (10.0, 0.0), 0.25)
            after = (mover["x"], mover["z"])
            self.assertTrue(fleet._segment_clear(before, after, [(0.0, 0.0, clearance, "EX-2")]))
            max_detour = max(max_detour, abs(mover["z"]))
            if not travelling:
                break
        self.assertFalse(travelling)
        self.assertGreater(max_detour, clearance)

    def test_occupied_destination_blocks_until_it_is_clear(self):
        fleet = self.fleet
        mover, obstacle = fleet.machines["EX-1"], fleet.machines["EX-2"]
        fleet.machines = {m["id"]: m for m in (mover, obstacle)}
        mover["x"], mover["z"] = -10.0, 0.0
        obstacle["x"], obstacle["z"] = 0.0, 0.0
        self.assertTrue(fleet._move(mover, (0.0, 0.0), 0.5))
        self.assertEqual((mover["x"], mover["z"]), (-10.0, 0.0))
        self.assertEqual(mover["blocked_by"], "EX-2")
        obstacle["x"] = 10.0
        fleet._move(mover, (0.0, 0.0), 0.5)
        self.assertGreater(mover["x"], -10.0)
        self.assertEqual(mover["blocked_by"], "")

    def test_full_job_and_breakdown_preserve_machine_clearance(self):
        self.fleet.job({"action": "start"})
        faulted = False
        for _ in range(2400):
            self.clock.now += 0.25
            state = self.fleet.state()
            if not faulted and any(t["part"] == "exc-west" and t["status"] == "running" for t in state["tasks"]):
                task = next(t for t in state["tasks"] if t["part"] == "exc-west")
                self.fleet.fault({"machine": task["machine"], "severity": 1.0})
                faulted = True
            if any(t["part"] == "signoff" and t["status"] == "ready" for t in state["tasks"]):
                self.fleet.job({"action": "approve"})
            machines = list(self.fleet.machines.values())
            for i, a in enumerate(machines):
                for b in machines[i + 1:]:
                    distance = math.hypot(a["x"] - b["x"], a["z"] - b["z"])
                    self.assertGreaterEqual(distance + 1e-6, self.fleet._radius(a) + self.fleet._radius(b) + CLEARANCE,
                                            (a["id"], b["id"], state["elapsed"]))
            if state["complete"] and all(m["status"] in ("idle", "broken") for m in state["machines"]):
                break
        self.assertTrue(faulted)
        self.assertTrue(self.fleet.state()["complete"])

    def test_every_step_is_inspected_by_the_drone_before_it_completes(self):
        self.fleet.job({"action": "start"})
        seen = set()
        for _ in range(2400):
            self.clock.now += 0.25
            state = self.fleet.state()
            if any(t["part"] == "signoff" and t["status"] == "ready" for t in state["tasks"]):
                self.fleet.job({"action": "approve"})
            if state["survey"]["id"]:
                seen.add((state["survey"]["task"], state["survey"]["verdict"]))
        self.assertTrue(self.fleet.state()["complete"])
        passed = {task for task, verdict in seen if verdict == "PASS"}
        self.assertEqual(passed, {t["id"] for t in self.fleet.state()["tasks"] if t["kind"] != "approve"})

    def test_failed_inspection_triggers_rework_then_passes(self):
        self.fleet.job({"action": "start"})
        self.fleet.job({"action": "defect"})
        verdicts = []
        last = 0
        for _ in range(2400):
            self.clock.now += 0.25
            state = self.fleet.state()
            if any(t["part"] == "signoff" and t["status"] == "ready" for t in state["tasks"]):
                self.fleet.job({"action": "approve"})
            if state["survey"]["id"] != last:
                last = state["survey"]["id"]
                verdicts.append((state["survey"]["task"], state["survey"]["attempt"], state["survey"]["verdict"]))
        first = verdicts[0]
        self.assertEqual(first[2], "FAIL")
        self.assertIn((first[0], 2, "PASS"), verdicts)
        self.assertTrue(self.fleet.state()["complete"])

    def test_walls_wait_for_supervisor_signoff(self):
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 300, approve=False)
        tasks = self.tasks()
        self.assertEqual(tasks["signoff"]["status"], "ready")
        self.assertEqual(tasks["wall-north"]["status"], "pending")
        with self.assertRaises(ValueError):
            Fleet(self.clock).job({"action": "approve"})
        self.fleet.job({"action": "approve"})
        run(self.fleet, self.clock, 300)
        self.assertTrue(self.fleet.state()["complete"])

    def test_inspection_cannot_pass_unworked_terrain(self):
        task = self.fleet._task("S1/grade-west")
        task["attempts"] = 1
        task["progress"] = 1.0
        survey = self.fleet._as_built(task, self.fleet.machines["DZ-1"])
        self.assertEqual(survey["verdict"], "FAIL")
        self.assertEqual(survey["coverage"], 0)
        self.assertGreater(survey["mean_abs"], 850)

    def test_excavation_grading_conserve_soil_and_change_cells(self):
        fleet, terrain = self.fleet, self.fleet.terrain["S1"]
        west = fleet._task("S1/exc-west")
        fleet._work_terrain(west, fleet.machines["EX-1"], west["duration"])
        self.assertEqual(west["progress"], 1)
        self.assertTrue(all(terrain["elevations"][i] < -0.8 for i in fleet._terrain_cells(west)))
        east = fleet._task("S1/exc-east")
        self.assertTrue(all(terrain["elevations"][i] == 0 for i in fleet._terrain_cells(east)))
        grade = fleet._task("S1/grade-west")
        before = terrain["stockpile_m3"]
        fleet._work_terrain(grade, fleet.machines["DZ-1"], grade["duration"])
        self.assertTrue(all(terrain["elevations"][i] == PAD_ELEVATION for i in fleet._terrain_cells(grade)))
        self.assertGreater(terrain["cut_m3"], before)
        self.assertGreater(terrain["fill_m3"], 0)
        area = 12 * 8 / len(terrain["elevations"])
        self.assertAlmostEqual(terrain["stockpile_m3"], -sum(terrain["elevations"]) * area)
        self.assertAlmostEqual(terrain["stockpile_m3"], terrain["cut_m3"] - terrain["fill_m3"])

    def test_roller_passes_and_moisture_drive_compaction_verdict(self):
        fleet, terrain = self.fleet, self.fleet.terrain["S1"]
        task = fleet._task("S1/compact")
        task["attempts"] = 1
        terrain["passes"] = [2] * len(terrain["passes"])
        self.assertEqual(fleet._as_built(task, fleet.machines["RL-1"])["verdict"], "FAIL")
        terrain["passes"] = [COMPACTION_PASSES] * len(terrain["passes"])
        self.assertEqual(fleet._as_built(task, fleet.machines["RL-1"])["verdict"], "PASS")
        terrain["moisture_pct"] = 4
        # Roller coverage does not certify density or moisture.
        self.assertEqual(fleet._as_built(task, fleet.machines["RL-1"])["verdict"], "PASS")
        sample = fleet._field_sample(task, 0, fleet.workers[0])
        self.assertEqual(sample["verdict"], "FAIL")
        self.assertLess(sample["relative_density_pct"], 95)

    def test_grading_waits_for_fill_instead_of_creating_soil(self):
        fleet, terrain = self.fleet, self.fleet.terrain["S1"]
        task = fleet._task("S1/grade-west")
        indices = fleet._terrain_cells(task)
        for index in indices:
            terrain["elevations"][index] = -1.0
        fleet._work_terrain(task, fleet.machines["DZ-1"], task["duration"])
        self.assertEqual(task["progress"], 0)
        self.assertIn("fill material", task["note"])
        self.assertEqual(terrain["fill_m3"], 0)
        self.assertTrue(all(terrain["elevations"][index] == -1.0 for index in indices))

    def test_forced_strip_defect_changes_ground_and_targets_only_failed_cells(self):
        fleet, terrain = self.fleet, self.fleet.terrain["S1"]
        task, machine = fleet._task("S1/exc-west"), fleet.machines["EX-1"]
        fleet._work_terrain(task, machine, task["duration"])
        before = list(terrain["elevations"])
        task["machine"], machine["task"] = machine["id"], task["id"]
        fleet.force_defect = True
        fleet._finish_inspection(task)
        self.assertEqual(task["review"]["verdict"], "FAIL")
        self.assertEqual(task["attempts"], 1)
        changed = [i for i, (a, b) in enumerate(zip(before, terrain["elevations"])) if a != b]
        self.assertGreater(len(changed), 0)
        self.assertLess(len(changed), len(fleet._terrain_cells(task)))
        damaged = list(terrain["elevations"])
        fleet._work_terrain(task, machine, task["duration"])
        self.assertEqual(set(task["work_queue"]), set(changed))
        self.assertTrue(all(terrain["elevations"][i] == damaged[i] for i in range(len(damaged)) if i not in changed))
        fleet._finish_inspection(task)
        self.assertEqual(task["review"]["verdict"], "PASS")
        self.assertEqual(task["status"], "done")

    def test_missing_measurements_are_unknown_not_pass(self):
        fleet, task = self.fleet, self.fleet._task("S1/exc-west")
        machine = fleet.machines["EX-1"]
        fleet._work_terrain(task, machine, task["duration"])
        task["attempts"] = 1
        fleet.terrain["S1"]["elevations"][fleet._terrain_cells(task)[0]] = float("nan")
        result = fleet._as_built(task, machine)
        self.assertEqual(result["verdict"], "UNKNOWN")
        self.assertLess(result["measurement_coverage"], 1)

    def test_reset_clears_terrain_and_snapshot_does_not_alias_cells(self):
        fleet, task = self.fleet, self.fleet._task("S1/exc-west")
        fleet._work_terrain(task, fleet.machines["EX-1"], task["duration"])
        state = fleet.state()
        self.assertNotIn("work_queue", state["tasks"][0])
        state["terrain"][0]["elevations"][0] = 999
        self.assertNotEqual(fleet.terrain["S1"]["elevations"][0], 999)
        fleet.job({"action": "reset"})
        self.assertTrue(all(value == 0 for value in fleet.terrain["S1"]["elevations"]))
        self.assertEqual(fleet.terrain["S1"]["stockpile_m3"], 0)

    def test_routes_around_reserved_stockpile_before_it_grows(self):
        fleet, mover = self.fleet, self.fleet.machines["EX-1"]
        x, z, radius, ident = fleet._stockpile(fleet.sites[0])
        mover["x"], mover["z"] = x - radius - 6, z
        goal = (x + radius + 6, z)
        clearance = radius + TRAVEL_RADIUS[mover["type"]] + CLEARANCE
        for _ in range(200):
            before = (mover["x"], mover["z"])
            moving = fleet._move(mover, goal, 0.25)
            self.assertTrue(fleet._segment_clear(before, (mover["x"], mover["z"]), [(x, z, clearance, ident)]))
            if not moving:
                break
        self.assertFalse(moving)

    def test_validation(self):
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "x"})
        with self.assertRaises(ValueError):
            self.fleet.fault({"machine": "nope", "severity": 0.5})
        with self.assertRaises(ValueError):
            self.fleet.fault({"machine": "EX-1", "severity": 2})


class FieldAcceptanceTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.fleet = Fleet(self.clock)
        self.fleet.plan({"action": "add", "x": 0, "z": 25, "width": 12, "length": 8, "height": 2.4, "rotation": 45})
        terrain = self.fleet.terrain["S1"]
        terrain["passes"] = [COMPACTION_PASSES] * len(terrain["passes"])
        terrain["elevations"] = [PAD_ELEVATION] * len(terrain["elevations"])
        for task in self.fleet.tasks:
            if task["kind"] in ("excavate", "grade"):
                task.update(status="done", review={"verdict": "PASS"})
        self.task = self.fleet._task("S1/compact")
        self.task.update(status="inspect", machine="RL-1", attempts=1, progress=1.0)
        self.fleet.machines["RL-1"]["task"] = self.task["id"]
        self.fleet.running = True

    def test_roller_pass_does_not_unlock_signoff_and_drone_never_certifies_density(self):
        self.fleet._finish_inspection(self.task)
        self.assertEqual(self.task["status"], "field_test")
        self.assertEqual(self.task["review"]["verdict"], "PENDING")
        self.assertIsNone(self.fleet.machines["RL-1"]["task"])
        self.assertFalse(self.fleet._acceptance_ready("S1"))
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "approve", "site": "S1"})
        run(self.fleet, self.clock, 100, approve=False)
        self.assertEqual(self.task["status"], "done")
        review = self.task["review"]
        self.assertEqual(review["source"], "roller + field tests")
        self.assertGreaterEqual(len(review["field_tests"]), 5)
        self.assertEqual(review["field_passed"], review["field_required"])
        self.assertTrue(all(test["technician"].startswith("HW-") and test["dry_density_kg_m3"] > 0
                            for test in review["field_tests"]))
        self.assertIsNone(self.fleet.drone["task"])
        self.assertEqual(self.fleet.state()["handoffs"][0]["status"], "AWAITING SUPERVISOR")
        state = self.fleet.job({"action": "approve", "site": "S1"})
        self.assertEqual(state["handoffs"][0]["status"], "ACCEPTED")

    def test_moisture_failure_requires_conditioning_and_recompaction(self):
        self.fleet.terrain["S1"]["moisture_pct"] = 4
        run(self.fleet, self.clock, 100, approve=False)
        self.assertEqual(self.task["review"]["verdict"], "FAIL")
        self.assertEqual(self.fleet._task("S1/signoff")["status"], "pending")
        self.assertIn("condition soil", self.task["note"])
        self.fleet.job({"action": "condition", "site": "S1"})
        self.assertTrue(all(p == 0 for p in self.fleet.terrain["S1"]["passes"]))
        run(self.fleet, self.clock, 150, approve=False)
        self.assertEqual(self.task["status"], "done")
        self.assertEqual(self.task["review"]["verdict"], "PASS")

    def test_changed_terrain_invalidates_sampling_and_approval(self):
        self.fleet._dispatch_field_tests()
        self.assertTrue(any(w["test_task"] == self.task["id"] for w in self.fleet.workers))
        self.fleet.terrain["S1"]["revision"] += 1
        run(self.fleet, self.clock, 0.25, approve=False)
        self.assertEqual(self.task["review"]["verdict"], "UNKNOWN")
        self.assertFalse(self.fleet._acceptance_ready("S1"))
        run(self.fleet, self.clock, 150, approve=False)
        self.assertTrue(self.fleet._acceptance_ready("S1"))
        self.fleet.terrain["S1"]["revision"] += 1
        with self.assertRaisesRegex(ValueError, "evidence"):
            self.fleet.job({"action": "approve", "site": "S1"})

    def test_missing_field_measurement_never_passes(self):
        original = self.fleet._field_sample

        def missing(task, index, worker):
            result = original(task, index, worker)
            result.update(verdict="UNKNOWN", relative_density_pct=None, dry_density_kg_m3=None, moisture_pct=None)
            return result

        self.fleet._field_sample = missing
        for _ in range(400):
            run(self.fleet, self.clock, 0.25, approve=False)
            if self.task["review"] and self.task["review"]["verdict"] == "UNKNOWN":
                break
        self.assertFalse(self.fleet._acceptance_ready("S1"))
        self.assertNotEqual(self.fleet._task("S1/signoff")["status"], "ready")
        self.assertEqual(self.task["review"]["verdict"], "UNKNOWN")

    def test_surface_review_contains_independent_rotated_checkpoints(self):
        task = self.fleet._task("S1/exc-west")
        terrain = self.fleet.terrain["S1"]
        terrain["excavated"] = [True] * len(terrain["excavated"])
        task["attempts"] = 1
        result = self.fleet._as_built(task, self.fleet.machines["EX-1"])
        self.assertEqual(result["verdict"], "PASS")
        self.assertEqual(len(result["checkpoints"]), 5)
        self.assertTrue(all(c["verdict"] == "PASS" and c["method"] == "simulated RTK rover"
                            for c in result["checkpoints"]))
        self.assertTrue(any(abs(c["x"]) > 0 for c in result["checkpoints"]))
        indices = self.fleet._terrain_cells(task)
        terrain["elevations"][indices[len(indices) // 10]] += 0.2
        result = self.fleet._terrain_survey(task, self.fleet.machines["EX-1"], False)
        self.assertGreater(result["within"], 0.95)
        self.assertEqual(result["verdict"], "FAIL")
        self.assertTrue(any(c["verdict"] == "FAIL" for c in result["checkpoints"]))

    def test_workers_wait_for_clear_routes_and_do_not_overlap_machines(self):
        self.fleet.job({"action": "speed", "speed": 4})
        for _ in range(120):
            self.clock.now += 0.25
            self.fleet.state()
            actors = list(self.fleet.machines.values()) + self.fleet.workers
            for i, a in enumerate(actors):
                for b in actors[i + 1:]:
                    self.assertGreaterEqual(math.dist((a["x"], a["z"]), (b["x"], b["z"])) + 1e-6,
                                            self.fleet._radius(a) + self.fleet._radius(b) + CLEARANCE)
            if self.task["status"] == "done":
                break
        self.assertEqual(self.task["status"], "done")


class ManualControlTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.fleet = Fleet(self.clock)
        self.fleet.plan({"action": "add", "x": 0, "z": 20, "width": 12, "length": 8, "height": 2.4})
        self.seq = 0

    def take(self, unit):
        state = self.fleet.manual_control({"action": "take", "unit": unit})
        self.token = state["control_token"]
        self.seq = 0
        return state

    def test_shift_stops_manual_and_resumes_autonomy_without_rearming_manual(self):
        self.fleet.job({"action": "start"})
        self.take("EX-1")
        self.clock.now = 719.8
        self.command(enable=True, forward=1)
        self.clock.now = 720.0
        state = self.fleet.state()
        self.assertAlmostEqual(state["clock_minutes"], 19 * 60)
        self.assertFalse(state["work_shift"])
        self.assertTrue(state["manual"]["stopped"])
        self.assertTrue(all(m["telemetry"]["speed_mps"] == 0 for m in state["machines"]))
        machine = self.fleet.machines["EX-1"]
        position = (machine["x"], machine["z"])
        self.command(enable=True, forward=1)
        self.clock.now += 0.25
        self.fleet.state()
        self.assertEqual((machine["x"], machine["z"]), position)
        with self.assertRaisesRegex(ValueError, "Off shift"):
            self.fleet.manual_control({"action": "rearm", "token": self.token})
        self.clock.now = 1440
        state = self.fleet.state()
        self.assertAlmostEqual(state["clock_minutes"], 7 * 60)
        self.assertTrue(state["work_shift"])
        self.assertTrue(state["manual"]["stopped"])
        self.command(enable=False)
        self.fleet.manual_control({"action": "rearm", "token": self.token})
        self.tick(enable=True, forward=1)
        self.assertNotEqual((machine["x"], machine["z"]), position)

    def test_overnight_skip_only_advances_clock_and_passive_curing(self):
        self.fleet.job({"action": "start"})
        task = self.fleet._task("S1/wall-north")
        task.update(status="curing", phase="curing", phase_progress=0, progress=0.75)
        self.clock.now = 720
        state = self.fleet.state()
        before = {m["id"]: (m["x"], m["z"]) for m in state["machines"]}
        worker_before = [(w["x"], w["z"]) for w in state["workers"]]
        state = self.fleet.job({"action": "morning"})
        self.assertTrue(state["work_shift"])
        self.assertAlmostEqual(state["clock_minutes"], 420)
        self.assertEqual(before, {m["id"]: (m["x"], m["z"]) for m in state["machines"]})
        self.assertEqual(worker_before, [(w["x"], w["z"]) for w in state["workers"]])
        self.assertEqual(task["status"], "done")
        with self.assertRaisesRegex(ValueError, "available only"):
            self.fleet.job({"action": "morning"})
        self.clock.now += 60
        self.assertAlmostEqual(self.fleet.state()["clock_minutes"], 480)

    def test_autonomous_units_pause_at_night_and_resume_at_seven(self):
        self.fleet.job({"action": "start"})
        self.clock.now = 720
        state = self.fleet.state()
        machines = [(m["x"], m["z"]) for m in state["machines"]]
        workers = [(w["x"], w["z"]) for w in state["workers"]]
        drones = [(d["x"], d["z"], d["alt"]) for d in state["drones"]]
        progress = [t["progress"] for t in state["tasks"]]
        for _ in range(8):
            self.clock.now += 0.25
            state = self.fleet.state()
        self.assertEqual(machines, [(m["x"], m["z"]) for m in state["machines"]])
        self.assertEqual(workers, [(w["x"], w["z"]) for w in state["workers"]])
        self.assertEqual(drones, [(d["x"], d["z"], d["alt"]) for d in state["drones"]])
        self.assertEqual(progress, [t["progress"] for t in state["tasks"]])
        self.clock.now = 1439.9
        self.fleet.state()
        self.clock.now = 1440.25
        state = self.fleet.state()
        self.assertTrue(state["work_shift"])
        self.assertNotEqual(machines, [(m["x"], m["z"]) for m in state["machines"]])

    def command(self, **axes):
        self.seq += 1
        return self.fleet.manual_control(dict(action="input", token=self.token, seq=self.seq, **axes))

    def tick(self, **axes):
        self.command(**axes)
        self.clock.now += 0.1
        return self.fleet.state()

    def assign(self, part, unit):
        task = self.fleet._task("S1/" + part)
        for dep in task["deps"]:
            self.fleet._task(dep)["status"] = "done"
        task.update(status="assigned", machine=unit, start=0.0)
        self.fleet.machines[unit]["task"] = task["id"]
        self.fleet.running = True
        return task

    def release(self):
        return self.fleet.manual_control({"action": "release", "token": self.token})

    def test_ground_unit_travel_speeds_increase_by_twenty_percent(self):
        expected = {"EX-1": 2.4, "DZ-1": 3.0, "RL-1": 2.4, "CP-1": 2.16}
        for ident, speed in expected.items():
            fleet = Fleet(self.clock)
            actor = fleet.machines[ident]
            fleet.machines = {ident: actor}
            fleet.workers = []
            actor.update(x=0.0, z=0.0)
            fleet._move(actor, (0.0, 30.0), 0.25)
            self.assertAlmostEqual(actor["z"], speed * 0.25)
        fleet = Fleet(self.clock)
        worker = fleet.workers[0]
        fleet.machines = {}
        fleet.workers = [worker]
        worker.update(x=0.0, z=0.0)
        fleet._move(worker, (0.0, 30.0), 0.25)
        self.assertAlmostEqual(worker["z"], 1.68 * 0.25)

    def test_worker_sprint_is_twice_walking_speed_and_watchdog_still_stops(self):
        worker = self.fleet.workers[0]
        self.fleet.workers = [worker]
        self.fleet.machines = {}
        worker.update(x=-40, z=-40)
        self.take(worker["id"])
        self.tick(enable=True, forward=1)
        walking = worker["z"] + 40
        self.tick(enable=True, forward=1, sprint=True)
        self.assertAlmostEqual(worker["z"] + 40 - walking, 2 * walking)
        stopped_at = worker["z"]
        self.clock.now += 1
        self.assertTrue(self.fleet.state()["manual"]["stopped"])
        self.assertEqual(worker["z"], stopped_at)

    def test_reinforcement_requires_two_workers_for_each_wall(self):
        self.fleet.running = True
        first, second = self.fleet.workers[:2]
        for side in ("north", "south", "east", "west"):
            task = self.fleet._task("S1/wall-" + side)
            task.update(status="crew", phase="reinforcement", phase_progress=0)
            first.update(crew_task=task["id"], state="crew_travel")
            first["x"], first["z"] = self.fleet._crew_target(task, first)
            self.fleet._step_crew(first, 1)
            self.assertEqual(task["phase_progress"], 0, side)
            second.update(crew_task=task["id"], state="crew_travel")
            second["x"], second["z"] = self.fleet._crew_target(task, second)
            self.fleet._step_crew(first, 0.1)
            progress = task["phase_progress"]
            self.assertGreater(progress, 0, side)
            self.fleet._step_crew(second, 0.1)
            self.assertEqual(task["phase_progress"], progress, side)
            second["x"] += 5
            self.fleet._step_crew(first, 0.1)
            self.assertEqual(task["phase_progress"], progress, side)
            first["crew_task"] = second["crew_task"] = ""

    def test_pump_and_worker_park_near_site_not_at_home(self):
        site = self.fleet.sites[0]
        pump = self.fleet.machines["CP-1"]
        worker = self.fleet.workers[0]
        self.fleet.machines = {pump["id"]: pump}
        self.fleet.workers = [worker]
        pump.update(x=site["x"] - 8, z=site["z"], _last_site=site["id"])
        worker.update(x=site["x"] + 8, z=site["z"], state="returning", _last_site=site["id"])
        for _ in range(120):
            self.fleet._step_machine(pump, 0.25)
            self.fleet._step_worker(worker, 0.25)
            if pump.get("_parked") and worker["state"] == "idle":
                break
        self.assertTrue(pump.get("_parked"))
        self.assertEqual(worker["state"], "idle")
        for actor in (pump, worker):
            self.assertGreater(math.dist((actor["x"], actor["z"]), actor["home"]), 5)
            self.assertLess(math.dist((actor["x"], actor["z"]), (site["x"], site["z"])), 30)
            self.assertNotIn(actor["id"], self.fleet._blockers(self.fleet._task("S1/wall-north")))

    def test_light_crew_sprints_and_stages_at_nearest_site(self):
        worker = self.fleet.workers[0]
        self.fleet.workers = [worker]
        self.fleet.machines = {}
        self.fleet.running = True
        self.fleet._dispatch_lights()
        light = next(item for item in self.fleet.lights if item["id"] == worker["light"])
        worker.update(x=light["x"] - 10, z=light["z"])
        start = worker["x"]
        self.fleet._step_light(worker, 0.25)
        self.assertAlmostEqual(worker["x"] - start, 2 * 1.68 * 0.25)
        worker.update(x=light["x"], z=light["z"])
        self.fleet._step_light(worker, 8)
        self.assertEqual(worker["state"], "returning")
        self.assertEqual(worker["_last_site"], "S1")
        self.assertEqual(light["status"], "deployed")

    def test_drone_lands_near_site_instead_of_returning_home(self):
        drone = self.fleet.drones["DR-1"]
        drone.update(x=0, z=20, alt=10, _last_site="S1", _parking=True)
        for _ in range(100):
            self.fleet._step_drone(0.25, drone)
            if not drone["_parking"]:
                break
        self.assertFalse(drone["_parking"])
        self.assertEqual(drone["alt"], 0)
        self.assertGreater(math.dist((drone["x"], drone["z"]), (16, -13)), 5)
        self.assertEqual(self.fleet._drone_snapshot(drone)["state"], "idle")

    def test_ownership_watchdog_deadman_and_explicit_rearm(self):
        self.take("EX-1")
        machine = self.fleet.machines["EX-1"]
        start = machine["z"]
        self.tick(forward=1)
        self.assertEqual(machine["z"], start)
        self.tick(enable=True, forward=1)
        self.assertGreater(machine["z"], start)
        stopped_at = machine["z"]
        self.clock.now += 3
        state = self.fleet.state()
        self.assertEqual(machine["z"], stopped_at)
        self.assertTrue(state["manual"]["stopped"])
        self.tick(enable=True, forward=1)
        self.assertEqual(machine["z"], stopped_at)
        with self.assertRaises(ValueError):
            self.fleet.manual_control({"action": "rearm", "token": self.token})
        self.command(enable=False)
        self.fleet.manual_control({"action": "rearm", "token": self.token})
        self.tick(enable=True, forward=1)
        self.assertGreater(machine["z"], stopped_at)
        with self.assertRaises(ValueError):
            self.fleet.manual_control({"action": "release", "token": "wrong"})
        with self.assertRaises(ValueError):
            self.take("HW-1")
        self.release()

    def test_validation_sequence_speed_and_reset(self):
        self.take("HW-1")
        for axis in (math.nan, math.inf, 2, True):
            with self.assertRaises(ValueError):
                self.command(enable=True, forward=axis)
        with self.assertRaisesRegex(ValueError, "work_step"):
            self.command(work_step=123)
        self.command(enable=True)
        with self.assertRaisesRegex(ValueError, "Stale"):
            self.fleet.manual_control({"action": "input", "token": self.token, "seq": self.seq})
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "speed", "speed": 4})
        self.fleet.job({"action": "reset"})
        self.assertIsNone(self.fleet.state()["manual"])
        with self.assertRaises(ValueError):
            self.command()

    def test_direct_drive_blocks_obstacles_without_autorouting(self):
        self.take("EX-1")
        actor = self.fleet.machines["EX-1"]
        actor.update(x=-18, z=-25, yaw=90)
        other = self.fleet.machines["EX-2"]
        other.update(x=-12, z=-25, fault=1.0)
        for _ in range(20):
            self.tick(enable=True, forward=1)
        self.assertLessEqual(actor["x"], other["x"] - 5.2 + 1e-6)
        self.assertEqual(actor["z"], -25)

    def test_excavator_cuts_at_bucket_and_conserves_soil_until_dump(self):
        task = self.assign("exc-west", "EX-1")
        actor = self.fleet.machines["EX-1"]
        actor.update(x=-3, z=17, yaw=0)
        actor["tool"].update(boom=0, stick=60, curl=0)
        self.take("EX-1")
        terrain = self.fleet.terrain["S1"]
        before = list(terrain["elevations"])
        self.tick(enable=True, curl=1)
        changed = [i for i, value in enumerate(terrain["elevations"]) if value != before[i]]
        self.assertTrue(changed)
        self.assertGreater(actor["tool"]["load"], 0)
        self.assertLess(len(changed), len(terrain["elevations"]) // 10)
        area = 0.25
        cut = -sum(terrain["elevations"]) * area
        self.assertAlmostEqual(cut, terrain["stockpile_m3"] + actor["tool"]["load"])
        # Move the rig to a reachable dump pose; dumping is separate from cutting.
        actor["tool"].update(boom=45, stick=40)
        tip = self.fleet._tool_point(actor)
        x, z, _, _ = self.fleet._stockpile(self.fleet.sites[0])
        actor["x"] += x - tip[0]
        actor["z"] += z - tip[2]
        self.tick(enable=True, curl=-1)
        self.assertEqual(actor["tool"]["load"], 0)
        self.assertAlmostEqual(cut, terrain["stockpile_m3"])
        self.assertNotEqual(task["status"], "done")

    def test_roller_needs_travel_and_does_not_finish_or_pass_from_parking(self):
        task = self.assign("compact", "RL-1")
        terrain = self.fleet.terrain["S1"]
        terrain["elevations"] = [PAD_ELEVATION] * len(terrain["elevations"])
        actor = self.fleet.machines["RL-1"]
        actor.update(x=0, z=17, yaw=0)
        self.take("RL-1")
        for _ in range(8):
            self.tick(enable=True, vibration=True)
        self.assertEqual(sum(terrain["passes"]), 0)
        for _ in range(8):
            self.tick(enable=True, vibration=True, forward=1)
        self.assertGreater(sum(terrain["passes"]), 0)
        before = list(terrain["passes"])
        for _ in range(8):
            self.tick(enable=True, vibration=True)
        self.assertEqual(terrain["passes"], before)
        self.assertLess(task["progress"], 1)
        self.assertNotEqual(self.fleet._task("S1/signoff")["status"], "ready")

    def test_machine_markers_follow_unfinished_work_and_stockpile(self):
        task = self.assign("exc-west", "EX-1")
        self.take("EX-1")
        terrain = self.fleet.terrain["S1"]
        cells = self.fleet._terrain_cells(task)
        first = self.fleet._manual_snapshot()
        self.assertTrue(first["target"])
        self.assertTrue(first["stockpile"])
        self.assertEqual(first["target_kind"], "excavate")
        marked = min(cells, key=lambda i: math.dist(self.fleet._cell_point(task, i),
                                                   (first["target_x"], first["target_z"])))
        terrain["excavated"][marked] = True
        following = self.fleet._manual_snapshot()
        self.assertNotEqual((following["target_x"], following["target_z"]),
                            (first["target_x"], first["target_z"]))
        for index in cells:
            terrain["excavated"][index] = True
        actor = self.fleet.machines["EX-1"]
        actor["tool"].update(load=1, load_site="S1")
        final = self.fleet._manual_snapshot()
        self.assertFalse(final["target"])
        self.assertTrue(final["stockpile"])

    def test_grading_compaction_and_drone_markers_use_actual_work(self):
        for part, unit, kind in (("grade-west", "DZ-1", "grade"), ("compact", "RL-1", "compact")):
            with self.subTest(kind=kind):
                self.setUp()
                task = self.assign(part, unit)
                self.take(unit)
                snapshot = self.fleet._manual_snapshot()
                self.assertEqual(snapshot["target_kind"], kind)
                cells = self.fleet._terrain_cells(task)
                terrain = self.fleet.terrain["S1"]
                if kind == "grade":
                    for index in cells:
                        terrain["graded"][index] = True
                else:
                    for index in cells:
                        terrain["passes"][index] = COMPACTION_PASSES
                self.assertFalse(self.fleet._manual_snapshot()["target"])

        self.setUp()
        task = self.assign("exc-west", "EX-1")
        task["status"] = "inspect"
        self.take("DR-1")
        self.tick(enable=True)
        first = self.fleet._manual_snapshot()
        self.assertEqual(first["target_kind"], "scan")
        cells = self.fleet._terrain_cells(task)
        marked = min(cells, key=lambda i: math.dist(self.fleet._cell_point(task, i),
                                                   (first["target_x"], first["target_z"])))
        task["scan_cells"].add(marked)
        following = self.fleet._manual_snapshot()
        self.assertNotEqual((following["target_x"], following["target_z"]),
                            (first["target_x"], first["target_z"]))

    def test_worker_repair_uses_ordered_actions_and_preserves_partial_handback(self):
        worker = self.fleet.workers[0]
        machine = self.fleet.machines["EX-1"]
        worker.update(machine="EX-1", state="travelling")
        machine["fault"] = 1
        self.take("HW-1")
        for _ in range(5):
            self.tick(enable=True, work=True)
        self.assertEqual(worker["repair"], 0)
        self.fleet._dispatch_workers()
        self.assertEqual(sum(w["machine"] == "EX-1" for w in self.fleet.workers), 1)
        worker.update(x=machine["x"], z=machine["z"] - 3.4)
        state = self.tick(enable=True)
        self.assertEqual(worker["repair"], 0)
        step = state["manual"]["work_step"]
        self.assertTrue(step["ready"])
        self.assertEqual(step["label"], "REVIEW FAULT")
        self.tick(enable=True, work=True)
        self.assertEqual(worker["repair"], 0)
        self.tick(enable=True, work=True, work_step="repair/wrong")
        self.assertEqual(worker["repair"], 0)
        for stage in range(1, 4):
            step = self.fleet._manual_snapshot()["work_step"]
            self.assertEqual(step["index"], stage)
            for _ in range(70):
                self.tick(enable=True, work=True, work_step=step["key"])
                if not worker["machine"] or self.fleet._manual_snapshot()["work_step"]["key"] != step["key"]:
                    break
            if stage < 3:
                progress = worker["repair"]
                self.assertEqual(machine["fault"], 1)
                self.tick(enable=True, work=True, work_step=step["key"])
                self.assertEqual(worker["repair"], progress)
                if stage == 1:
                    self.release()
                    self.assertEqual(worker["repair"], progress)
                    self.take("HW-1")
        self.assertEqual(machine["fault"], 0)
        self.assertIsNone(worker["machine"])

    def test_repair_fault_change_invalidates_old_step(self):
        worker, machine = self.fleet.workers[0], self.fleet.machines["EX-1"]
        self.fleet.fault({"machine": "EX-1", "severity": 1, "kind": "mechanical"})
        worker.update(machine="EX-1", state="travelling", x=machine["x"], z=machine["z"] - 3.4)
        self.take("HW-1")
        step = self.fleet._manual_snapshot()["work_step"]
        self.tick(enable=True, work=True, work_step=step["key"])
        self.assertGreater(worker["repair"], 0)
        self.fleet.fault({"machine": "EX-1", "severity": 1, "kind": "comms"})
        self.assertEqual(worker["repair"], 0)
        self.tick(enable=True, work=True, work_step=step["key"])
        self.assertEqual(worker["repair"], 0)

    def test_loaded_excavator_handback_unloads_before_resuming(self):
        task = self.assign("exc-west", "EX-1")
        actor = self.fleet.machines["EX-1"]
        self.fleet.machines = {"EX-1": actor}
        self.fleet.workers = []
        actor.update(x=-3, z=17, yaw=0)
        actor["tool"].update(boom=0, stick=60, curl=0)
        self.take("EX-1")
        self.tick(enable=True, curl=1)
        load = actor["tool"]["load"]
        self.assertGreater(load, 0)
        terrain = self.fleet.terrain["S1"]
        before = terrain["stockpile_m3"]
        state = self.release()
        self.assertIsNone(state["manual"])
        self.assertEqual(actor["tool"]["load"], load)
        self.assertEqual(self.fleet._machine_status(actor), "unloading")
        position = (actor["x"], actor["z"])
        actor["fault"] = 1
        self.fleet._step_machine(actor, 0.1)
        self.assertEqual((actor["x"], actor["z"]), position)
        self.assertEqual(actor["tool"]["load"], load)
        actor["fault"] = 0
        self.fleet.running = False
        self.fleet._step_machine(actor, 0.1)
        self.assertEqual((actor["x"], actor["z"]), position)
        self.fleet.running = True
        saved_route = self.fleet._route
        self.fleet._route = lambda machine, goal: (None, "blocked")
        self.fleet._step_machine(actor, 0.1)
        self.assertEqual(actor["blocked_by"], "stockpile access obstructed")
        self.assertEqual(actor["tool"]["load"], load)
        self.fleet._route = saved_route
        for _ in range(1000):
            self.fleet._step_machine(actor, 0.1)
            if not actor["tool"]["load"]:
                break
        self.assertEqual(actor["tool"]["load"], 0)
        self.assertAlmostEqual(terrain["stockpile_m3"], before + load)
        self.assertEqual(actor["task"], task["id"])
        self.assertNotEqual(task["status"], "done")
        for _ in range(1000):
            self.fleet._step_machine(actor, 0.1)
            if task["status"] in ("running", "inspect"):
                break
        self.assertIn(task["status"], ("running", "inspect"))

    def sampling_fixture(self):
        task = self.assign("compact", "RL-1")
        terrain = self.fleet.terrain["S1"]
        terrain["passes"] = [COMPACTION_PASSES] * len(terrain["passes"])
        terrain["elevations"] = [PAD_ELEVATION] * len(terrain["elevations"])
        for item in self.fleet.tasks:
            if item["kind"] in ("excavate", "grade"):
                item.update(status="done", review={"verdict": "PASS"})
        task.update(status="inspect", attempts=1, progress=1.0)
        self.fleet._finish_inspection(task)
        worker = self.fleet.workers[0]
        self.take(worker["id"])
        self.fleet.manual_control({"action": "assign", "token": self.token, "target": task["id"]})
        return task, worker, terrain

    def prepare_manual_reading(self, task, worker):
        worker["x"], worker["z"] = self.fleet._cell_point(task, task["test_indices"][len(task["field_tests"])])
        step = self.fleet._manual_snapshot()["work_step"]
        self.tick(enable=True, work=True, work_step=step["key"])
        reading = self.fleet._manual_snapshot()["work_step"]
        for _ in range(21):
            self.tick(enable=True, work=True, work_step=reading["key"])
        return self.fleet._manual_snapshot()

    def test_manual_field_sampling_uses_required_points_and_existing_acceptance(self):
        task, worker, _ = self.sampling_fixture()
        previous_key = ""
        for sample, point in enumerate(task["test_indices"]):
            worker["x"], worker["z"] = self.fleet._cell_point(task, point)
            if previous_key:
                self.tick(enable=True, work=True, work_step=previous_key)
                self.assertEqual(worker["test_elapsed"], 0)
            step = self.fleet._manual_snapshot()["work_step"]
            self.assertEqual(step["index"], sample + 1)
            self.assertEqual(step["phase"], "setup")
            self.tick(enable=True, work=True)
            self.assertEqual(self.fleet._manual_snapshot()["work_step"]["phase"], "setup")
            self.tick(enable=True, work=True, work_step=step["key"])
            reading = self.fleet._manual_snapshot()["work_step"]
            self.assertEqual(reading["phase"], "reading")
            self.tick(enable=True, work=True, work_step=step["key"])
            self.assertEqual(worker["test_elapsed"], 0)
            for _ in range(21):
                self.tick(enable=True, work=True, work_step=reading["key"])
            snapshot = self.fleet._manual_snapshot()
            self.assertEqual(snapshot["work_step"]["phase"], "record")
            self.assertEqual(snapshot["sample_preview"]["verdict"], "PASS")
            self.assertEqual(len(task["field_tests"]), sample)
            self.assertFalse(self.fleet._acceptance_ready("S1"))
            self.tick(enable=True, work=True, work_step=reading["key"])
            self.assertEqual(len(task["field_tests"]), sample)
            self.tick(enable=True, work=True, work_step=snapshot["work_step"]["key"])
            self.assertEqual(len(task["field_tests"]), sample + 1)
            previous_key = snapshot["work_step"]["key"]
            if not worker["test_task"]:
                break
        self.assertEqual(task["status"], "done")
        self.assertTrue(self.fleet._acceptance_ready("S1"))
        self.assertEqual(task["review"]["field_passed"], task["review"]["field_required"])

    def test_manual_sample_interruption_handback_and_terrain_change(self):
        task, worker, terrain = self.sampling_fixture()
        snapshot = self.prepare_manual_reading(task, worker)
        record_key = snapshot["work_step"]["key"]
        self.tick(enable=True, forward=1)
        self.assertEqual(self.fleet._manual_snapshot()["work_step"]["phase"], "setup")
        self.assertIsNone(worker["_pending_sample"])
        self.tick(enable=True, work=True, work_step=record_key)
        self.assertFalse(task["field_tests"])

        snapshot = self.prepare_manual_reading(task, worker)
        self.tick(enable=True, work=True, work_step=snapshot["work_step"]["key"])
        self.assertEqual(len(task["field_tests"]), 1)
        snapshot = self.prepare_manual_reading(task, worker)
        self.assertEqual(snapshot["work_step"]["phase"], "record")
        self.release()
        self.assertIsNone(worker["_pending_sample"])
        self.assertEqual(len(task["field_tests"]), 1)

        self.take(worker["id"])
        snapshot = self.prepare_manual_reading(task, worker)
        terrain["revision"] += 1
        snapshot = self.fleet._manual_snapshot()
        self.assertNotIn("sample_preview", snapshot)
        self.tick(enable=True, work=True, work_step=snapshot["work_step"]["key"])
        self.assertNotEqual(task["status"], "done")
        self.assertEqual(len(task["field_tests"]), 1)

    def test_blade_grades_only_when_engaged_and_moving(self):
        task = self.assign("grade-west", "DZ-1")
        terrain = self.fleet.terrain["S1"]
        terrain["elevations"] = [-0.86] * len(terrain["elevations"])
        actor = self.fleet.machines["DZ-1"]
        actor.update(x=-3, z=17, yaw=0)
        self.take("DZ-1")
        for _ in range(8):
            self.tick(enable=True, forward=1)
        self.assertFalse(any(terrain["graded"]))
        actor["tool"]["blade"] = -0.04
        for _ in range(8):
            self.tick(enable=True, forward=1)
        self.assertTrue(any(terrain["graded"]))
        self.assertLess(task["progress"], 1)

    def test_concrete_pump_requires_nozzle_position_and_pours_each_section(self):
        task = self.assign("wall-north", "CP-1")
        task.update(phase="pour", progress=0.5)
        actor = self.fleet.machines["CP-1"]
        actor.update(x=task["x"], z=task["z"], yaw=0)
        actor["tool"].update(hoist=0, extension=4)
        self.take("CP-1")
        self.tick(enable=True, work=True)
        self.assertEqual(sum(task["poured_sections"]), 0)
        for section in range(4):
            point = self.fleet._wall_target(task)
            dx, dz = point[0] - actor["x"], point[1] - actor["z"]
            actor["yaw"] = math.degrees(math.atan2(dx, dz))
            actor["tool"].update(extension=math.hypot(dx, dz), hoist=2.4)
            for _ in range(25):
                self.tick(enable=True, work=True)
                if task["poured_sections"][section] >= 1:
                    break
            self.assertEqual(task["poured_sections"][section], 1)
            if section == 0:
                self.release()
                self.assertEqual(task["poured_sections"], [1, 0, 0, 0])
                self.take("CP-1")
        self.assertEqual(task["status"], "curing")
        self.assertIsNone(actor["task"])
        self.assertNotEqual(task["status"], "done")
        for _ in range(210):
            self.tick()
        self.assertEqual(task["status"], "done")
        self.assertIn("no strength certification", task["note"])

    def test_worker_formwork_failure_blocks_rebar_and_pour_until_rechecked(self):
        task = self.fleet._task("S1/wall-north")
        task.update(status="crew", phase="formwork")
        self.fleet.running = True
        self.fleet.force_defect = True
        self.fleet._dispatch_crews()
        worker = next(w for w in self.fleet.workers if w["crew_task"] == task["id"])
        self.assertEqual(worker["crew_task"], task["id"])
        self.fleet._step_concrete(100)
        self.assertEqual(task["phase_progress"], 0)
        self.fleet._step_crew(worker, 0.1)
        self.assertEqual(task["phase_progress"], 0)

        def assemble_phase():
            for _ in range(4):
                worker["x"], worker["z"] = self.fleet._crew_target(task)
                self.fleet._step_crew(worker, 100)

        assemble_phase()
        self.assertEqual((task["phase"], task["status"]), ("formwork", "crew"))
        self.assertEqual(task["review"]["verdict"], "FAIL")
        self.assertEqual(sum(task["poured_sections"]), 0)
        assemble_phase()
        self.assertEqual(task["phase"], "reinforcement")
        self.fleet._dispatch_crews()
        partner = next(w for w in self.fleet.workers if w is not worker and w["crew_task"] == task["id"])
        leader = next(w for w in self.fleet.workers if w["crew_task"] == task["id"])
        for _ in range(4):
            worker["x"], worker["z"] = self.fleet._crew_target(task, worker)
            partner["x"], partner["z"] = self.fleet._crew_target(task, partner)
            self.fleet._step_crew(leader, 100)
        self.assertEqual((task["phase"], task["status"]), ("pour", "ready"))
        self.fleet._step_crew(partner if partner is not leader else worker, 0.1)
        self.assertFalse(worker["crew_task"])
        self.assertFalse(partner["crew_task"])
        self.assertEqual([r["verdict"] for r in task["phase_reviews"]], ["FAIL", "PASS", "PASS"])
        self.assertTrue(all("simulated" in r["source"] for r in task["phase_reviews"]))

    def test_manual_rebar_needs_local_stationary_input_and_preserves_handback(self):
        task = self.fleet._task("S1/wall-north")
        for dep in task["deps"]:
            self.fleet._task(dep)["status"] = "done"
        task.update(status="crew", phase="reinforcement", progress=0.25)
        worker = self.fleet.workers[0]
        self.take(worker["id"])
        self.fleet.running = True
        self.fleet.manual_control({"action": "assign", "token": self.token, "target": task["id"]})
        self.fleet._dispatch_crews()
        partner = next(w for w in self.fleet.workers if w is not worker and w["crew_task"] == task["id"])
        self.tick(enable=True, work=True)
        self.assertEqual(task["phase_progress"], 0)
        worker["x"], worker["z"] = self.fleet._crew_target(task, worker)
        partner["x"], partner["z"] = self.fleet._crew_target(task, partner)
        self.tick(enable=True)
        self.assertEqual(task["phase_progress"], 0)
        self.tick(enable=True, work=True, forward=1)
        self.assertEqual(task["phase_progress"], 0)
        self.tick(enable=True, work=True)
        self.assertGreater(task["phase_progress"], 0)
        progress = task["phase_progress"]
        self.assertTrue(self.fleet._manual_snapshot()["target"])
        self.release()
        self.assertEqual(worker["crew_task"], task["id"])
        self.assertEqual(task["phase_progress"], progress)
        self.fleet.running = False
        self.fleet._step_crew(worker, 100)
        self.assertEqual(task["phase_progress"], progress)
        self.fleet.running = True
        for _ in range(4):
            worker["x"], worker["z"] = self.fleet._crew_target(task, worker)
            partner["x"], partner["z"] = self.fleet._crew_target(task, partner)
            self.fleet._step_crew(worker, 100)
        self.assertEqual(task["phase"], "pour")

    def test_pump_cannot_be_assigned_before_reinforcement_check(self):
        task = self.fleet._task("S1/wall-north")
        for dep in task["deps"]:
            self.fleet._task(dep)["status"] = "done"
        task.update(status="ready", phase="formwork")
        self.fleet.running = True
        self.take("CP-1")
        with self.assertRaisesRegex(ValueError, "Formwork and reinforcement"):
            self.fleet.manual_control({"action": "assign", "token": self.token, "target": task["id"]})

    def test_worker_step_button_stops_at_section_boundary_and_rejects_rework_replay(self):
        task = self.fleet._task("S1/wall-north")
        for dep in task["deps"]:
            self.fleet._task(dep)["status"] = "done"
        task.update(status="crew", phase="formwork")
        worker = self.fleet.workers[0]
        self.take(worker["id"])
        self.fleet.running = True
        state = self.fleet.manual_control({"action": "assign", "token": self.token, "target": task["id"]})
        step = state["manual"]["work_step"]
        self.assertFalse(step["ready"])
        self.command(enable=True, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0)

        worker["x"], worker["z"] = self.fleet._crew_target(task)
        self.command(enable=False, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0)
        self.command(enable=True, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0.25)
        worker["x"], worker["z"] = self.fleet._crew_target(task)
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0.25)
        next_step = self.fleet._manual_snapshot()["work_step"]
        self.assertEqual(next_step["index"], 2)
        self.command(enable=True, work=True, work_step=next_step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0.5)

        task["phase_progress"] = 0.75
        worker["x"], worker["z"] = self.fleet._crew_target(task)
        last_step = self.fleet._manual_snapshot()["work_step"]
        self.fleet.force_defect = True
        self.command(enable=True, work=True, work_step=last_step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["review"]["verdict"], "FAIL")
        worker["x"], worker["z"] = self.fleet._crew_target(task)
        self.assertNotEqual(self.fleet._manual_snapshot()["work_step"]["key"], step["key"])
        self.command(enable=True, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 100)
        self.assertEqual(task["phase_progress"], 0)
        self.assertIsNone(self.fleet.machines["CP-1"]["task"])
        self.assertEqual(task["phase"], "formwork")

    def test_pump_nozzle_can_reach_ten_meter_wall(self):
        self.take("CP-1")
        for _ in range(90):
            self.tick(enable=True, lift=1)
        self.assertGreaterEqual(self.fleet._tool_point(self.fleet.machines["CP-1"])[1], 10.0)

    def test_manual_partial_handback_preserves_completed_terrain_cells(self):
        task = self.assign("exc-west", "EX-1")
        terrain = self.fleet.terrain["S1"]
        actor = self.fleet.machines["EX-1"]
        indices = self.fleet._terrain_cells(task)
        for index in indices[:20]:
            terrain["elevations"][index] = PAD_ELEVATION
            terrain["excavated"][index] = True
        task["manual_work"] = True
        self.take("EX-1")
        self.release()
        self.fleet._work_terrain(task, actor, 0)
        self.assertFalse(set(indices[:20]) & set(task["work_queue"]))

    def test_drone_requires_altitude_camera_and_spatial_coverage(self):
        task = self.assign("exc-west", "EX-1")
        task["status"] = "inspect"
        terrain = self.fleet.terrain["S1"]
        terrain["elevations"] = [PAD_ELEVATION] * len(terrain["elevations"])
        terrain["excavated"] = [True] * len(terrain["excavated"])
        task["attempts"] = 1
        self.take("DR-1")
        drone = self.fleet.drone
        drone.update(x=-3, z=20, alt=2)
        self.tick(enable=True, work=True)
        self.assertEqual(drone["scan"], 0)
        drone.update(alt=10, gimbal=0)
        self.tick(enable=True, work=True)
        self.assertEqual(drone["scan"], 0)
        drone["gimbal"] = -45
        for _ in range(10):
            self.tick(enable=True, work=True)
        self.assertGreater(drone["scan"], 0)
        self.assertLess(drone["scan"], 1)
        self.assertNotEqual(task["status"], "done")
        for index in self.fleet._terrain_cells(task):
            drone["x"], drone["z"] = self.fleet._cell_point(task, index)
            self.tick(enable=True, work=True)
            if task["status"] == "done":
                break
        self.assertEqual(task["status"], "done")

    def test_handback_resumes_partial_work_and_other_units_keep_working(self):
        self.take("EX-1")
        self.fleet.job({"action": "start"})
        for _ in range(60):
            self.tick()
        self.assertIsNone(self.fleet.machines["EX-1"]["task"])
        self.assertIsNotNone(self.fleet.machines["EX-2"]["task"])
        self.release()
        run(self.fleet, self.clock, 600)
        self.assertTrue(self.fleet.state()["complete"])


    def test_manual_light_step_preserves_assignment_and_progress_on_handback(self):
        self.fleet.running = True
        self.fleet._dispatch_lights()
        worker = next(w for w in self.fleet.workers if w["light"])
        tower = next(t for t in self.fleet.lights if t["id"] == worker["light"])
        tower["progress"] = 0.5
        worker.update(x=math.copysign(89.0, tower["x"]), z=tower["z"])
        state = self.take(worker["id"])
        step = state["manual"]["work_step"]
        self.assertEqual(step["label"], "ERECT " + tower["id"])
        self.assertFalse(step["ready"])
        self.assertEqual((tower["status"], tower["worker"], tower["progress"]), ("deploying", worker["id"], 0.5))
        self.command(enable=True, forward=1, heading=90 if tower["x"] > 0 else 270)
        self.fleet._step_manual(worker, 3)
        self.assertGreater(abs(worker["x"]), 90)
        self.assertTrue(self.fleet._manual_snapshot()["work_step"]["ready"])
        self.command(enable=True, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 2)
        self.assertEqual(tower["progress"], 0.75)
        self.command(enable=False, work=True, work_step=step["key"])
        self.fleet._step_manual(worker, 20)
        self.assertEqual(tower["progress"], 0.75)
        self.release()
        self.assertEqual(worker["light"], tower["id"])
        self.assertEqual(worker["state"], "light_travel")
        self.fleet._step_worker(worker, 0.25)
        self.fleet._step_worker(worker, 8)
        self.assertEqual(tower["progress"], 1)
        self.assertEqual(tower["status"], "deployed")


class DroneAndLightingTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.fleet = Fleet(self.clock)
        self.fleet.plan({"action": "add", "x": 0, "z": 25, "width": 12, "length": 8, "height": 2.4})

    def test_drones_only_claim_their_specialized_checks(self):
        self.fleet.running = True
        excavation = self.fleet._task("S1/exc-west")
        grade = self.fleet._task("S1/grade-west")
        excavation.update(status="inspect", finished=2.0)
        grade.update(status="inspect", finished=1.0)
        self.fleet._step_drone(0.25, self.fleet.drones["DR-1"])
        self.fleet._step_drone(0.25, self.fleet.drones["DR-2"])
        self.assertEqual(self.fleet.drones["DR-1"]["task"], excavation["id"])
        self.assertEqual(self.fleet.drones["DR-2"]["task"], grade["id"])
        self.assertEqual((excavation["status"], grade["status"]), ("inspecting", "inspecting"))
        state = self.fleet.state()
        self.assertEqual([d["inspection_kind"] for d in state["drones"]], ["excavate", "grade"])
        self.assertTrue(all("simulated" in d["sensors"] for d in state["drones"]))

    def test_second_drone_manual_watchdog_and_handback(self):
        self.fleet.running = True
        task = self.fleet._task("S1/grade-west")
        task.update(status="inspect", machine="DZ-1")
        response = self.fleet.manual_control({"action": "take", "unit": "DR-2"})
        token = response["control_token"]
        response = self.fleet.manual_control({"action": "input", "token": token, "seq": 0,
                                             "enable": True, "forward": 1})
        self.clock.now += 0.1
        state = self.fleet.state()
        drone = self.fleet.drones["DR-2"]
        self.assertGreater(drone["z"], -13)
        self.assertEqual(drone["task"], task["id"])
        self.assertEqual(state["manual"]["unit"], "DR-2")
        self.assertEqual(state["manual"]["type"], "drone")
        self.clock.now += 1
        self.assertTrue(self.fleet.state()["manual"]["stopped"])
        stopped = drone["z"]
        self.clock.now += 0.5
        self.fleet.state()
        self.assertEqual(drone["z"], stopped)
        self.fleet.manual_control({"action": "release", "token": token})
        self.assertEqual(drone["state"], "flying")
        self.assertEqual(drone["task"], task["id"])

    def test_workers_erect_towers_and_repairs_preempt_deployment(self):
        self.assertTrue(all(tower["status"] == "pending" for tower in self.fleet.state()["lights"]))
        self.fleet.running = True
        self.fleet._dispatch_lights()
        self.assertEqual(sum(bool(w["light"]) for w in self.fleet.workers), 4)
        worker = next(w for w in self.fleet.workers if w["light"])
        tower = next(t for t in self.fleet.lights if t["id"] == worker["light"])
        worker.update(x=tower["x"], z=tower["z"])
        for _ in range(32):
            self.fleet._step_worker(worker, 0.25)
        self.assertEqual(tower["status"], "deployed")
        self.assertEqual(tower["progress"], 1.0)
        self.assertFalse(worker["light"])
        self.assertEqual(worker["state"], "returning")
        # Occupy the remaining idle workers so a repair must interrupt light setup.
        for item in self.fleet.workers:
            if not item["light"]:
                item["state"] = "returning"
        pending = {t["id"]: t["progress"] for t in self.fleet.lights if t["worker"]}
        self.fleet.machines["EX-1"]["fault"] = 1.0
        self.fleet._dispatch_workers()
        repairer = next(w for w in self.fleet.workers if w["machine"] == "EX-1")
        self.assertFalse(repairer["light"])
        self.assertTrue(any(t["id"] in pending and t["status"] == "pending" and not t["worker"]
                            and t["progress"] == pending[t["id"]] for t in self.fleet.lights))

    def test_tower_deployment_continues_after_job_stops(self):
        self.fleet.elapsed = 1.0
        run(self.fleet, self.clock, 160, approve=False)
        self.assertTrue(all(t["status"] == "deployed" and t["progress"] == 1 for t in self.fleet.lights))
        self.assertFalse(any(w["light"] for w in self.fleet.workers))

    def test_rotated_excavation_anchors_keep_tracks_outside_the_pad(self):
        self.fleet = Fleet(self.clock)
        self.fleet.plan({"action": "add", "x": 0, "z": 25, "width": 20, "length": 8, "height": 2.4, "rotation": 90})
        for part in ("exc-west", "exc-east"):
            task = self.fleet._task("S1/" + part)
            self.assertAlmostEqual(task["x"], 0)
            self.assertGreater(abs(task["z"] - 25), 10 + TRAVEL_RADIUS["excavator"] + CLEARANCE)
            machine = self.fleet.machines["EX-1"]
            machine.update(x=task["x"], z=task["z"], task=task["id"])
            task.update(machine=machine["id"], status="assigned")
            self.fleet._step_machine(machine, 0.25)
            self.assertEqual(machine["yaw"], 180 if part == "exc-west" else 0)


class MultiSiteTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.fleet = Fleet(self.clock)

    def add(self, x, z, width=12, length=8, height=2.4):
        return self.fleet.plan({"action": "add", "x": x, "z": z, "width": width,
                                "length": length, "height": height})

    def test_planning_validation_and_reset(self):
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "start"})
        self.add(-16, 0)
        with self.assertRaises(ValueError):
            self.add(-10, 0)
        with self.assertRaises(ValueError):
            self.add(80, 0, width=30)
        with self.assertRaises(ValueError):
            self.add(float("nan"), 0)
        with self.assertRaises(ValueError):
            self.add(-18, -20)
        self.add(16, 0)
        self.fleet.job({"action": "start"})
        with self.assertRaises(ValueError):
            self.fleet.plan({"action": "clear"})
        with self.assertRaises(ValueError):
            self.fleet.plan({"action": "remove", "site": "S1"})
        state = self.fleet.job({"action": "reset"})
        self.assertEqual(len(state["sites"]), 2)
        self.assertEqual(len(state["tasks"]), 20)
        state = self.fleet.plan({"action": "remove", "site": "S1"})
        self.assertEqual([s["id"] for s in state["sites"]], ["S2"])
        self.assertTrue(all(t["site"] == "S2" for t in state["tasks"]))
        self.assertEqual(self.fleet.plan({"action": "clear"})["sites"], [])

    def test_dimensions_scale_tasks_and_surveys(self):
        self.add(-16, 0)
        state = self.add(18, 3, width=16, length=10, height=4.8)
        tasks = {(t["site"], t["part"]): t for t in state["tasks"]}
        self.assertAlmostEqual(tasks["S2", "exc-west"]["duration"] / tasks["S1", "exc-west"]["duration"], 160 / 96)
        self.assertAlmostEqual(tasks["S2", "wall-north"]["duration"] / tasks["S1", "wall-north"]["duration"], 16 / 12 * 2)
        self.assertEqual(tasks["S2", "grade-west"]["deps"], ["S2/exc-west", "S2/exc-east"])
        survey = self.fleet._as_built(self.fleet._task("S2/grade-west"), {"fault": 0.0})
        self.assertEqual((survey["site"], survey["cols"], survey["rows"]), ("S2", 32, 20))
        self.assertEqual(len(survey["cells"]), 640)

    def test_expanded_field_bounds(self):
        state = self.add(84, 0)
        self.assertEqual(state["sites"][0]["x"], 84)
        with self.assertRaisesRegex(ValueError, "180 m field"):
            self.add(85, 40, width=12)

    def test_rotated_plan_work_points_bounds_and_routing(self):
        state = self.fleet.plan({"action": "add", "x": 0, "z": 25, "width": 20,
                                 "length": 8, "height": 2.4, "rotation": 90})
        tasks = {t["part"]: t for t in state["tasks"]}
        self.assertAlmostEqual(tasks["exc-west"]["x"], 0)
        self.assertAlmostEqual(tasks["exc-west"]["z"], 38.2)
        self.assertAlmostEqual(tasks["wall-north"]["x"], 7.3)
        with self.assertRaisesRegex(ValueError, "180 m field"):
            Fleet(self.clock).plan({"action": "add", "x": 85, "z": 40, "width": 8,
                                    "length": 20, "height": 2.4, "rotation": 90})
        with self.assertRaisesRegex(ValueError, "15-degree"):
            Fleet(self.clock).plan({"action": "add", "x": 0, "z": 25, "width": 20,
                                    "length": 8, "height": 2.4, "rotation": 17})
        building = (-10, 21, 10, 29, "S1", 90)
        self.assertFalse(self.fleet._segment_clear((-8, 25), (8, 25), [], [building]))
        self.assertTrue(self.fleet._segment_clear((-8, 35), (8, 35), [], [building]))

    def test_preview_uses_placement_rules_without_changing_state(self):
        self.add(0, 25, width=12, length=8)
        candidates = [
            ({"x": 40, "z": 30, "width": 12, "length": 8, "height": 3, "rotation": 45}, None),
            ({"x": 1, "z": 25, "width": 12, "length": 8, "height": 3, "rotation": 45}, "footprints"),
            ({"x": 89, "z": 30, "width": 12, "length": 8, "height": 3, "rotation": 45}, "field"),
            ({"x": -18, "z": -20, "width": 12, "length": 8, "height": 3, "rotation": 0}, "staging"),
            ({"x": -56, "z": -36, "width": 36, "length": 36, "height": 3, "rotation": 45}, "Wall work"),
            ({"x": 40, "z": 30, "width": 12, "length": 8, "height": 3, "rotation": 17}, "15-degree"),
        ]
        before = (len(self.fleet.sites), len(self.fleet.tasks), self.fleet.next_site, self.fleet.revision)
        for candidate, error in candidates:
            with self.subTest(candidate=candidate):
                if error is None:
                    self.assertEqual(self.fleet.validate_plan(candidate), {"valid": True})
                else:
                    with self.assertRaisesRegex(ValueError, error) as preview_error:
                        self.fleet.validate_plan(candidate)
                    with self.assertRaises(ValueError) as add_error:
                        self.fleet.plan(dict(candidate, action="add"))
                    self.assertEqual(str(preview_error.exception), str(add_error.exception))
        self.assertEqual((len(self.fleet.sites), len(self.fleet.tasks), self.fleet.next_site, self.fleet.revision), before)

    def test_preview_respects_site_limit(self):
        for z in (15, 45, 75):
            for x in (-76, -38, 0, 38, 76):
                state = self.add(x, z, width=8, length=8)
        self.assertEqual(len(state["sites"]), 15)
        self.assertEqual(len(state["tasks"]), 150)
        self.assertEqual(state["max_sites"], 15)
        with self.assertRaisesRegex(ValueError, "At most 15"):
            self.fleet.validate_plan({"x": 0, "z": 70, "width": 12, "length": 8, "height": 3})
        with self.assertRaisesRegex(ValueError, "At most 15"):
            self.add(0, 70)
        self.fleet.plan({"action": "remove", "site": "S15"})
        self.assertEqual(len(self.add(76, 75, width=8, length=8)["sites"]), 15)

    def test_rotated_job_completes_with_inspections(self):
        self.fleet.plan({"action": "add", "x": 0, "z": 25, "width": 12,
                         "length": 8, "height": 2.4, "rotation": 45})
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 600)
        state = self.fleet.state()
        self.assertTrue(state["complete"], [(t["name"], t["status"], t["note"]) for t in state["tasks"]])
        self.assertTrue(all(t["review"] and t["review"]["verdict"] == "PASS"
                            for t in state["tasks"] if t["kind"] != "approve"))

    def test_maximum_building_and_scaled_wall_clearance(self):
        state = self.add(0, 27, width=36, length=36, height=10)
        self.assertEqual((state["sites"][0]["width"], state["sites"][0]["height"]), (36, 10))
        wall = self.fleet._task("S1/wall-north")
        self.assertGreater(self.fleet._work_radius(wall), 18)
        with self.assertRaises(ValueError):
            self.add(0, 27, width=36.1)
        with self.assertRaises(ValueError):
            self.add(0, 27, height=10.1)
        self.fleet.job({"action": "start"})
        self.fleet.job({"action": "speed", "speed": 4})
        run(self.fleet, self.clock, 600)
        state = self.fleet.state()
        self.assertTrue(state["complete"])
        self.assertTrue(all(t["review"] is not None and t["review"]["verdict"] == "PASS"
                            for t in state["tasks"] if t["kind"] != "approve"))

    def test_forced_defect_fails_for_large_and_small_surveys(self):
        for width, length in ((8, 8), (36, 36)):
            fleet = Fleet(self.clock)
            fleet.plan({"action": "add", "x": 0, "z": 27, "width": width, "length": length, "height": 10})
            machine = fleet.machines["EX-1"]
            for part in ("exc-west", "grade-west", "compact"):
                for seed in range(10):
                    fleet.rng.seed(seed)
                    fleet.force_defect = True
                    result = fleet._as_built(fleet._task("S1/" + part), machine)
                    self.assertEqual(result["verdict"], "FAIL", (width, part, seed))
                    self.assertGreater(result["samples"], 0)
                    self.assertEqual(result["machine"], "EX-1")

    def test_machine_telemetry_and_step_review_are_retained(self):
        self.add(-16, 0)
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 1, approve=False)
        state = self.fleet.state()
        machine = next(m for m in state["machines"] if m["task"] and m["status"] == "travelling")
        telemetry = machine["telemetry"]
        self.assertGreater(telemetry["speed_mps"], 0)
        self.assertGreater(telemetry["distance_m"], 0)
        self.assertEqual(telemetry["drive_load_pct"], 40)
        self.fleet.fault({"machine": machine["id"], "severity": 0.5})
        run(self.fleet, self.clock, 1, approve=False)
        machine = next(m for m in self.fleet.state()["machines"] if m["id"] == machine["id"])
        self.assertEqual(machine["telemetry"]["drive_load_pct"], 0)
        self.assertEqual(machine["status"], "faulted")
        self.fleet.fault({"machine": machine["id"], "severity": 0})
        self.fleet.job({"action": "defect"})
        run(self.fleet, self.clock, 300, approve=False)
        state = self.fleet.state()
        self.assertEqual(next(t for t in state["tasks"] if t["part"] == "signoff")["status"], "ready")
        for task in state["tasks"]:
            if task["kind"] in ("excavate", "grade", "compact"):
                review = task["review"]
                self.assertEqual(review["verdict"], "PASS")
                self.assertGreaterEqual(review["within"], 0.95)
                self.assertGreater(review["samples"], 0)
                self.assertLessEqual(review["mean_abs"], review["max_abs"])
                self.assertNotIn("cells", review)
        self.assertTrue(any(t["attempts"] > 0 for t in state["tasks"]))

    def test_add_plan_during_job_starts_from_excavation_and_runs_concurrently(self):
        self.add(-16, 0)
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 5, approve=False)
        before = self.fleet.state()
        self.assertTrue(any(t["site"] == "S1" and t["status"] in ("assigned", "running")
                            for t in before["tasks"]))
        state = self.add(16, 0)
        self.assertTrue(state["running"])
        new_tasks = [t for t in state["tasks"] if t["site"] == "S2"]
        self.assertTrue(any(t["kind"] == "excavate" and t["status"] in ("ready", "assigned") for t in new_tasks))
        self.assertTrue(all(t["status"] == "pending" for t in new_tasks if t["kind"] != "excavate"))
        self.assertEqual(len(state["tasks"]), 20)
        both_working = False
        for _ in range(2400):
            self.clock.now += 0.25
            state = self.fleet.state()
            tasks = {t["id"]: t for t in state["tasks"]}
            both_working |= len({t["site"] for t in state["tasks"] if t["status"] == "running"}) == 2
            for task in state["tasks"]:
                if task["status"] in ("ready", "assigned", "running", "inspect", "inspecting", "done"):
                    self.assertTrue(all(tasks[dep]["status"] == "done" for dep in task["deps"]), task["id"])
                if task["part"] == "signoff" and task["status"] == "ready":
                    self.fleet.job({"action": "approve", "site": task["site"]})
            if state["complete"]:
                break
        self.assertTrue(both_working)
        self.assertTrue(state["complete"])

    def test_plan_after_completion_preserves_completed_work(self):
        self.add(-16, 0)
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 600)
        before = self.fleet.state()
        self.assertTrue(before["complete"])
        state = self.add(16, 0)
        self.assertFalse(state["complete"])
        self.assertFalse(state["running"])
        self.assertTrue(all(t["status"] == "done" for t in state["tasks"] if t["site"] == "S1"))
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 600)
        self.assertTrue(self.fleet.state()["complete"])

    def test_fast_forward_advances_time_and_preserves_steps_and_signoff(self):
        self.add(0, 0)
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 2, approve=False)
        before = self.fleet.state()["elapsed"]
        self.fleet.job({"action": "speed", "speed": 4})
        run(self.fleet, self.clock, 2, approve=False)
        self.assertAlmostEqual(self.fleet.state()["elapsed"] - before, 8.0)
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "speed", "speed": True})
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "speed", "speed": 100})
        original_step = self.fleet._step

        def checked_step(dt):
            original_step(dt)
            machines = list(self.fleet.machines.values())
            for i, a in enumerate(machines):
                for b in machines[i + 1:]:
                    self.assertGreaterEqual(math.dist((a["x"], a["z"]), (b["x"], b["z"])) + 1e-6,
                                            self.fleet._radius(a) + self.fleet._radius(b) + CLEARANCE)

        self.fleet._step = checked_step
        for _ in range(1600):
            self.clock.now += 0.25
            state = self.fleet.state()
            tasks = {t["id"]: t for t in state["tasks"]}
            for task in state["tasks"]:
                if task["status"] in ("ready", "assigned", "running", "inspect", "inspecting", "done"):
                    self.assertTrue(all(tasks[dep]["status"] == "done" for dep in task["deps"]), task["id"])
            if tasks["S1/signoff"]["status"] == "ready":
                break
        self.assertEqual(tasks["S1/signoff"]["status"], "ready")
        self.assertTrue(all(t["status"] == "pending" for t in state["tasks"] if t["kind"] == "wall"))
        self.fleet.job({"action": "approve", "site": "S1"})
        run(self.fleet, self.clock, 200, approve=False)
        self.assertTrue(self.fleet.state()["complete"])
        self.fleet.job({"action": "speed", "speed": 1})
        self.assertEqual(self.fleet.state()["speed"], 1)
        self.assertEqual(self.fleet.job({"action": "reset"})["speed"], 1)

    def test_parallel_sites_clearance_and_independent_approvals(self):
        self.add(-16, 0)
        self.add(16, 0)
        self.fleet.job({"action": "start"})
        concurrent = False
        for _ in range(2400):
            self.clock.now += 0.25
            state = self.fleet.state()
            running_sites = {t["site"] for t in state["tasks"] if t["status"] == "running"}
            concurrent |= len(running_sites) == 2
            if all(any(t["site"] == site and t["part"] == "signoff" and t["status"] == "ready"
                       for t in state["tasks"]) for site in ("S1", "S2")):
                break
        self.assertTrue(concurrent)
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "approve"})
        self.fleet.job({"action": "approve", "site": "S1"})
        run(self.fleet, self.clock, 30, approve=False)
        state = self.fleet.state()
        self.assertTrue(all(t["status"] == "pending" for t in state["tasks"]
                            if t["site"] == "S2" and t["kind"] == "wall"))
        self.fleet.job({"action": "approve", "site": "S2"})
        for _ in range(3000):
            self.clock.now += 0.25
            state = self.fleet.state()
            machines = list(self.fleet.machines.values())
            for i, a in enumerate(machines):
                for b in machines[i + 1:]:
                    self.assertGreaterEqual(math.dist((a["x"], a["z"]), (b["x"], b["z"])) + 1e-6,
                                            self.fleet._radius(a) + self.fleet._radius(b) + CLEARANCE)
                for site in state["sites"]:
                    walls = any(t["site"] == site["id"] and t["kind"] == "wall"
                                and (t["progress"] > 0 or t["attempts"] > 0 or t["status"] in
                                     ("crew", "assigned", "running", "inspect", "inspecting", "done"))
                                for t in state["tasks"])
                    if walls:
                        radius = TRAVEL_RADIUS[a["type"]] + CLEARANCE
                        inside = (abs(a["x"] - site["x"]) < site["width"] / 2 + radius - 1e-6
                                  and abs(a["z"] - site["z"]) < site["length"] / 2 + radius - 1e-6)
                        self.assertFalse(inside, (a["id"], site["id"], state["elapsed"]))
            if state["complete"]:
                break
        self.assertTrue(state["complete"])


if __name__ == "__main__":
    unittest.main()
