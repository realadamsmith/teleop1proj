import http.client
import json
import threading
import unittest
from http.server import ThreadingHTTPServer

from server import Handler, Simulator


class Clock:
    def __init__(self):
        self.now = 0.0

    def __call__(self):
        return self.now


def command(**overrides):
    result = {
        "deadman": False, "estop": False, "reset": False,
        "forward": 0, "turn": 0, "boom": 0,
    }
    result.update(overrides)
    return result


class SimulatorTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.sim = Simulator(self.clock)

    def test_watchdog_limits_motion_even_after_long_disconnect(self):
        self.sim.control(command(deadman=True, forward=1))
        self.clock.now = 10
        state = self.sim.state()
        self.assertAlmostEqual(state["z"], 1.5 * 0.35)
        self.assertFalse(state["command_live"])
        self.assertEqual(state["forward"], 0)

    def test_stop_latches_and_reset_requires_released_deadman(self):
        self.sim.control(command(deadman=True, forward=1))
        self.sim.control(command(estop=True))
        state = self.sim.control(command(deadman=True, forward=1, reset=True))
        self.assertTrue(state["estop"])
        self.assertEqual(state["forward"], 0)
        state = self.sim.control(command(reset=True))
        self.assertFalse(state["estop"])
        self.assertFalse(state["command_live"])
        self.assertEqual(state["forward"], 0)

    def test_release_stops_and_boom_is_bounded(self):
        self.sim.control(command(deadman=True, boom=1))
        for i in range(1, 21):
            self.clock.now = i * 0.3
            self.sim.control(command(deadman=True, boom=1))
        self.assertEqual(self.sim.state()["boom"], 45)
        self.sim.control(command())
        self.clock.now += 1
        self.assertEqual(self.sim.state()["boom"], 45)

    def test_release_stops_drive_immediately(self):
        self.sim.control(command(deadman=True, forward=1))
        self.clock.now = 0.1
        self.sim.control(command())
        self.clock.now = 1
        self.assertAlmostEqual(self.sim.state()["z"], 0.15)

    def test_rejects_invalid_control(self):
        for data in (command(forward=float("nan")), command(turn=2),
                     command(forward=10**400), command(deadman=1), {}, []):
            with self.subTest(data=data), self.assertRaises(ValueError):
                self.sim.control(data)

    def plan_and_position(self):
        self.sim.task({"action": "plan", "x": 0, "z": 5})
        self.sim.x, self.sim.z = 1.75, 0

    def tick(self, seconds=0.5, **overrides):
        self.clock.now += seconds
        return self.sim.control(command(**overrides))

    def test_invalid_task_does_not_change_status(self):
        bad_tasks = (
            {}, [], {"action": "complete"}, {"action": "plan", "x": 99, "z": 0},
            {"action": "plan", "x": float("nan"), "z": 0}, {"action": "plan", "x": True, "z": 0},
            {"action": "start"}, {"action": "cancel"})
        for data in bad_tasks:
            with self.subTest(data=data), self.assertRaises(ValueError):
                self.sim.task(data)
        self.assertEqual(self.sim.state()["task_status"], "unassigned")

    def test_plan_places_an_adjacent_dump_zone_inside_the_site(self):
        state = self.sim.task({"action": "plan", "x": 15, "z": 2})
        self.assertEqual((state["dump_x"], state["dump_z"]), (11.5, 2))
        self.assertEqual((state["task_status"], state["dig_volume"]), ("ready", 9))

    def test_start_requires_reach_and_released_controls(self):
        self.sim.task({"action": "plan", "x": 0, "z": 5})
        with self.assertRaisesRegex(ValueError, "Drive within"):
            self.sim.task({"action": "start"})
        self.sim.x, self.sim.z = 1.75, 0
        self.sim.control(command(deadman=True))
        with self.assertRaisesRegex(ValueError, "Release"):
            self.sim.task({"action": "start"})
        self.tick(0.5)
        self.assertEqual(self.sim.task({"action": "start"})["task_status"], "running")

    def test_autonomous_dig_moves_the_whole_pile_and_conserves_volume(self):
        self.plan_and_position()
        self.tick(0.1)
        self.sim.task({"action": "start"})
        for _ in range(200):
            state = self.tick(0.5, deadman=True, forward=1)
            self.assertAlmostEqual(
                state["dig_volume"] + state["dump_volume"] + state["load"], 9)
            self.assertEqual((state["x"], state["z"]), (1.75, 0))
            if state["task_status"] == "completed" and state["phase"] == "idle":
                break
        self.assertEqual((state["dig_volume"], state["dump_volume"], state["cycles"]), (0, 9, 6))
        self.assertEqual(state["arm"], 0)

    def test_damaged_track_raises_torque_and_pulls_the_machine_sideways(self):
        healthy = self.sim.control(command(deadman=True, forward=1))
        self.assertAlmostEqual(healthy["torque_left"], 45)
        self.assertEqual(healthy["alert"], "")
        self.sim.set_fault({"system": "left_track", "severity": 0.8})
        state = self.sim.control(command(deadman=True, forward=1))
        self.assertGreater(state["torque_left"], 70)
        self.assertAlmostEqual(state["torque_right"], 45)
        self.assertLess(state["actual_speed"], state["commanded_speed"])
        self.assertIn("Left track", state["alert"])
        self.clock.now += 0.3
        state = self.sim.state()
        self.assertGreater(state["yaw"], 180)  # a weak left track veers left (yaw wraps below 0)

    def test_hydraulic_fault_slows_the_dig_but_still_moves_the_pile(self):
        def run(severity):
            self.setUp()
            self.sim.set_fault({"system": "hydraulics", "severity": severity})
            self.plan_and_position()
            self.tick(0.1)
            self.sim.task({"action": "start"})
            elapsed = 0.0
            for _ in range(2000):
                state = self.tick(0.5, deadman=True)
                elapsed += 0.5
                if state["task_status"] == "completed" and state["phase"] == "idle":
                    return elapsed, state
            self.fail("dig did not finish")

        healthy_time, healthy = run(0)
        slow_time, slow = run(0.8)
        self.assertGreater(slow_time, healthy_time * 1.5)
        self.assertGreater(slow["cycles"], healthy["cycles"])
        self.assertEqual((slow["dig_volume"], slow["dump_volume"]), (0, 9))

    def test_fault_validation_and_clear(self):
        with self.assertRaises(ValueError):
            self.sim.set_fault({"system": "engine", "severity": 0.5})
        with self.assertRaises(ValueError):
            self.sim.set_fault({"system": "drivetrain", "severity": 2})
        self.sim.set_fault({"system": "drivetrain", "severity": 0.6})
        state = self.sim.set_fault({"system": "all", "severity": 0})
        self.assertEqual(state["fault_drivetrain"], 0)
        self.assertEqual(state["alert"], "")

    def test_link_loss_and_estop_pause_autonomy_until_recovery(self):
        self.plan_and_position()
        self.tick(0.1)
        self.sim.task({"action": "start"})
        self.tick(0.5)
        self.clock.now += 60
        state = self.sim.state()
        self.assertEqual(state["cycles"], 0)
        self.assertFalse(state["autonomy_live"])
        self.tick(0.1, estop=True)
        self.assertEqual(self.sim.state()["task_status"], "paused")
        with self.assertRaisesRegex(ValueError, "E-stop"):
            self.sim.task({"action": "start"})
        self.tick(0.1, reset=True)
        self.assertEqual(self.sim.task({"action": "start"})["task_status"], "running")

    def test_cancel_returns_bucket_load_and_stows_arm(self):
        self.plan_and_position()
        self.tick(0.1)
        self.sim.task({"action": "start"})
        for _ in range(8):
            state = self.tick(0.5)
        self.assertEqual(state["phase"], "to_dump")
        state = self.sim.task({"action": "cancel"})
        self.assertEqual((state["task_status"], state["load"], state["dig_volume"]), ("ready", 0, 9))
        for _ in range(4):
            state = self.tick(0.5)
        self.assertEqual((state["phase"], state["boom"]), ("idle", 15))


class ApiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()
        cls.thread.join()

    def request(self, method, path, body=None, headers=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.server.server_port, timeout=2)
        try:
            conn.request(method, path, body=body, headers=headers or {})
            response = conn.getresponse()
            return response.status, json.loads(response.read())
        finally:
            conn.close()

    def test_round_trip_and_invalid_payload(self):
        status, state = self.request("GET", "/state")
        self.assertEqual(status, 200)
        self.assertIn("command_live", state)
        status, state = self.request(
            "POST", "/control", json.dumps(command()), {"Content-Type": "application/json"})
        self.assertEqual(status, 200)
        self.assertFalse(state["command_live"])
        status, result = self.request(
            "POST", "/control", "{}", {"Content-Type": "application/json"})
        self.assertEqual(status, 400)
        self.assertIn("error", result)

    def test_manual_takeover_api_requires_owned_token_and_sequence(self):
        headers = {"Content-Type": "application/json"}
        status, state = self.request("POST", "/fleet/manual",
                                     json.dumps({"action": "take", "unit": "DR-1"}), headers)
        self.assertEqual(status, 200)
        self.assertEqual(state["schema"], 12)
        token = state["control_token"]
        try:
            status, state = self.request("POST", "/fleet/manual",
                                         json.dumps({"action": "input", "token": token, "seq": 1,
                                                     "enable": True, "lift": 1}), headers)
            self.assertEqual(status, 200)
            self.assertEqual(state["manual"]["unit"], "DR-1")
            status, _ = self.request("POST", "/fleet/manual",
                                     json.dumps({"action": "release", "token": "wrong"}), headers)
            self.assertEqual(status, 400)
        finally:
            status, state = self.request("POST", "/fleet/manual",
                                         json.dumps({"action": "release", "token": token}), headers)
            self.assertEqual(status, 200)
            self.assertIsNone(state["manual"])

    def test_rejects_browser_origin_and_untrusted_host(self):
        status, _ = self.request("GET", "/state", headers={"Origin": "https://example.com"})
        self.assertEqual(status, 403)
        status, _ = self.request("GET", "/state", headers={"Host": "example.com"})
        self.assertEqual(status, 403)

    def test_task_endpoint_plans_and_rejects_invalid_action(self):
        status, result = self.request(
            "POST", "/task", json.dumps({"action": "plan", "x": 2, "z": 3}),
            {"Content-Type": "application/json"})
        self.assertEqual(status, 200)
        self.assertEqual(result["task_status"], "ready")
        status, result = self.request(
            "POST", "/task", json.dumps({"action": "invalid"}),
            {"Content-Type": "application/json"})
        self.assertEqual(status, 400)
        self.assertIn("error", result)

    def test_fleet_plan_endpoint(self):
        headers = {"Content-Type": "application/json"}
        plan = {"action": "add", "x": 0, "z": 10, "width": 12, "length": 8, "height": 3, "rotation": 15}
        try:
            status, result = self.request("POST", "/fleet/validate-plan", json.dumps(plan), headers)
            self.assertEqual((status, result), (200, {"valid": True}))
            status, before = self.request("GET", "/fleet")
            self.assertEqual(before["sites"], [])
            status, state = self.request("POST", "/fleet/plan", json.dumps(plan), headers)
            self.assertEqual(status, 200)
            self.assertEqual(state["sites"][0]["height"], 3)
            self.assertEqual(state["sites"][0]["rotation"], 15)
            self.assertEqual(len(state["tasks"]), 10)
            self.assertEqual(len(state["workers"]), 5)
            status, state = self.request("POST", "/fleet/job",
                                         json.dumps({"action": "random_faults", "enabled": True}), headers)
            self.assertEqual((status, state["random_faults"]), (200, True))
            status, state = self.request("POST", "/fleet/fault",
                                         json.dumps({"machine": "EX-1", "severity": 1, "kind": "comms"}), headers)
            self.assertEqual(status, 200)
            self.assertEqual(next(m for m in state["machines"] if m["id"] == "EX-1")["fault_kind"], "comms")
            status, result = self.request("POST", "/fleet/plan", json.dumps(plan), headers)
            self.assertEqual(status, 400)
            self.assertIn("error", result)
            status, result = self.request("POST", "/fleet/validate-plan", json.dumps(plan), headers)
            self.assertEqual(status, 400)
            self.assertIn("footprints", result["error"])
            status, latest = self.request("GET", "/fleet")
            self.assertEqual(status, 200)
            self.assertEqual(latest["session"], state["session"])
            self.assertGreater(latest["revision"], state["revision"])
            status, state = self.request("POST", "/fleet/job", json.dumps({"action": "speed", "speed": 4}), headers)
            self.assertEqual((status, state["speed"]), (200, 4))
            status, result = self.request("POST", "/fleet/job", json.dumps({"action": "speed", "speed": 3}), headers)
            self.assertEqual(status, 400)
            self.assertIn("error", result)
        finally:
            self.request("POST", "/fleet/plan", json.dumps({"action": "clear"}), headers)


if __name__ == "__main__":
    unittest.main()
