import math
import unittest

from fleet import CLEARANCE, FLEET, TRAVEL_RADIUS, Fleet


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
        run(self.fleet, self.clock, 400)
        state = self.fleet.state()
        self.assertTrue(state["complete"])
        tasks = self.tasks()
        self.assertLessEqual(tasks["exc-west"]["end"], tasks["grade-west"]["start"] + 1e-6)
        self.assertLessEqual(tasks["compact"]["end"], tasks["wall-north"]["start"] + 1e-6)

    def test_breakdown_reassigns_and_keeps_progress(self):
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 12)
        task = self.tasks()["exc-west"]
        broken = task["machine"]
        progress = task["progress"]
        self.assertGreater(progress, 0.0)
        self.fleet.fault({"machine": broken, "severity": 1.0})
        run(self.fleet, self.clock, 1)
        moved = self.tasks()["exc-west"]
        self.assertNotEqual(moved["machine"], broken)
        self.assertGreaterEqual(moved["progress"], progress)
        self.assertEqual(self.fleet.state()["reassignments"], 1)
        run(self.fleet, self.clock, 400)
        self.assertTrue(self.fleet.state()["complete"])

    def test_sole_machine_failure_blocks_task_until_recovered(self):
        self.fleet.job({"action": "start"})
        self.fleet.fault({"machine": "RL-1", "severity": 1.0})
        run(self.fleet, self.clock, 60)
        self.assertNotEqual(self.tasks()["compact"]["status"], "done")
        self.fleet.fault({"machine": "RL-1", "severity": 0.0})
        run(self.fleet, self.clock, 300)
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

    def test_idle_machines_return_home_and_pad_clears_before_walls(self):
        self.fleet.job({"action": "start"})
        walls_started_with_machines_inside = False
        for _ in range(1800):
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
        homes = {ident: (x, z) for ident, _, x, z in FLEET}
        self.assertTrue(all(math.dist((m["x"], m["z"]), homes[m["id"]]) < 0.5 for m in state["machines"]))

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
        for _ in range(1600):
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
        for _ in range(1600):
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

    def test_degraded_machine_produces_worse_work(self):
        fleet = Fleet(self.clock, seed=3)
        fleet.plan({"action": "add", "x": 0, "z": 0, "width": 12, "length": 8, "height": 2.4})
        weak = {"fault": 0.7}
        strong = {"fault": 0.0}
        task = {"id": "S1/grade-west", "site": "S1", "part": "grade-west",
                "name": "g", "kind": "grade", "attempts": 0}
        fleet.rng.seed(1)
        bad = sum(fleet._as_built(dict(task), weak)["within"] < 0.95 for _ in range(20))
        fleet.rng.seed(1)
        good = sum(fleet._as_built(dict(task), strong)["within"] < 0.95 for _ in range(20))
        self.assertGreater(bad, good)

    def test_validation(self):
        with self.assertRaises(ValueError):
            self.fleet.job({"action": "x"})
        with self.assertRaises(ValueError):
            self.fleet.fault({"machine": "nope", "severity": 0.5})
        with self.assertRaises(ValueError):
            self.fleet.fault({"machine": "EX-1", "severity": 2})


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
        self.assertAlmostEqual(tasks["exc-west"]["z"], 30)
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
        for x, z in ((-65, 20), (-25, 30), (25, 30), (65, 20)):
            self.add(x, z)
        with self.assertRaisesRegex(ValueError, "At most 4"):
            self.fleet.validate_plan({"x": 0, "z": 70, "width": 12, "length": 8, "height": 3})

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
            for part in ("exc-west", "grade-west", "compact", "wall-north"):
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
        self.assertTrue(any(t["kind"] == "excavate" and t["status"] == "assigned" for t in new_tasks))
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
        run(self.fleet, self.clock, 400)
        before = self.fleet.state()
        self.assertTrue(before["complete"])
        state = self.add(16, 0)
        self.assertFalse(state["complete"])
        self.assertFalse(state["running"])
        self.assertTrue(all(t["status"] == "done" for t in state["tasks"] if t["site"] == "S1"))
        self.fleet.job({"action": "start"})
        run(self.fleet, self.clock, 400)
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
                                     ("assigned", "running", "inspect", "inspecting", "done"))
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
