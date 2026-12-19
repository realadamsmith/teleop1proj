#!/usr/bin/env python3
"""Loopback-only, simulation-only excavator service."""

import json
import math
import threading
import time
from fleet import Fleet
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


HOST = "127.0.0.1"
PORT = 8765
WATCHDOG_SECONDS = 0.35
LINK_TIMEOUT_SECONDS = 1.0
SITE_LIMIT = 16.0
ZONE_RADIUS = 1.6
DUMP_OFFSET = 3.5
MIN_REACH = 4.0
MAX_REACH = 6.0
PILE_VOLUME = 9.0
BUCKET_VOLUME = 1.5
BOOM_MIN, BOOM_MAX = -10.0, 45.0

# Arm pose as (swing relative to the tracks, boom, stick, bucket), in degrees.
IDLE_POSE = (0.0, 15.0, 75.0, 60.0)
FAULT_SYSTEMS = ("left_track", "right_track", "hydraulics", "drivetrain")
# Typical hydraulic demand (% of rated) for each autonomous phase on a healthy machine.
PHASE_LOAD = {"to_dig": 35.0, "dig": 70.0, "to_dump": 55.0, "release": 30.0, "stow": 25.0}
PHASE_SECONDS = {"to_dig": 1.4, "dig": 1.6, "to_dump": 1.4, "release": 1.0, "stow": 1.5}


GROUND_CLEARANCE = 0.05


def bucket_tip_height(boom, stick, bucket):
    """Approximate bucket tip height above ground for the rig's link lengths (3 m, 2 m, 0.5 m)."""
    return (1.6 + 3.0 * math.sin(math.radians(boom))
            - 2.0 * math.sin(math.radians(stick - boom))
            - 0.5 * math.sin(math.radians(stick + bucket - boom)))


def angle_delta(start, end):
    return (end - start + 180.0) % 360.0 - 180.0


class Simulator:
    def __init__(self, clock=time.monotonic):
        self.clock = clock
        self.lock = threading.Lock()
        self.last_update = clock()
        self.deadline = self.last_update
        self.heartbeat = self.last_update
        self.x = 0.0
        self.z = 0.0
        self.yaw = 0.0
        self.arm, self.boom, self.stick, self.bucket = IDLE_POSE
        self.forward = 0.0
        self.turn = 0.0
        self.boom_input = 0.0
        self.estop = False
        self.faults = {name: 0.0 for name in FAULT_SYSTEMS}
        self.task_status = "unassigned"
        self.dig = (0.0, 0.0)
        self.dump = (0.0, 0.0)
        self.dig_volume = 0.0
        self.dump_volume = 0.0
        self.load = 0.0
        self.cycles = 0
        self.phase = "idle"
        self.phase_elapsed = 0.0
        self.phase_start = IDLE_POSE

    def _track_eff(self, name):
        # Fraction of commanded output a track still delivers given wear and drivetrain drag.
        return max(0.25, 1.0 - 0.55 * self.faults[name] - 0.35 * self.faults["drivetrain"])

    def _hydraulic_eff(self):
        return max(0.3, 1.0 - 0.6 * self.faults["hydraulics"])

    def _advance(self, now):
        start = self.last_update
        # Integrate only the part of the interval covered by a live command.
        dt = max(0.0, min(now, self.deadline) - start)
        if dt:
            left = (self.forward + self.turn) * self._track_eff("left_track")
            right = (self.forward - self.turn) * self._track_eff("right_track")
            self.yaw = (self.yaw + (left - right) / 2.0 * 45.0 * dt) % 360.0
            angle = math.radians(self.yaw)
            speed = (left + right) / 2.0 * 1.5
            self.x += math.sin(angle) * speed * dt
            self.z += math.cos(angle) * speed * dt
            wanted = max(BOOM_MIN, min(BOOM_MAX,
                         self.boom + self.boom_input * 25.0 * self._hydraulic_eff() * dt))
            # Manual boom control stops the bucket from digging into the ground.
            if bucket_tip_height(wanted, self.stick, self.bucket) >= GROUND_CLEARANCE \
                    or wanted >= self.boom:
                self.boom = wanted
        if now >= self.deadline:
            self.forward = self.turn = self.boom_input = 0.0
        # Autonomy only progresses while the operator link is healthy.
        if self.phase != "idle" and not self.estop and self.task_status != "paused":
            live = max(0.0, min(now, self.heartbeat + LINK_TIMEOUT_SECONDS) - start)
            self._run_phase(live * self._hydraulic_eff())
        self.last_update = now

    def _begin(self, phase):
        self.phase = phase
        self.phase_elapsed = 0.0
        self.phase_start = (self.arm, self.boom, self.stick, self.bucket)

    def _target(self, phase):
        def swing(point):
            bearing = math.degrees(math.atan2(point[0] - self.x, point[1] - self.z))
            return angle_delta(self.yaw, bearing)

        if phase == "to_dig":
            return (swing(self.dig), 28.0, 40.0, 0.0)
        if phase == "dig":
            return (swing(self.dig), 20.0, 70.0, 50.0)
        if phase == "to_dump":
            return (swing(self.dump), 38.0, 55.0, 50.0)
        if phase == "release":
            return (swing(self.dump), 38.0, 55.0, -10.0)
        return IDLE_POSE

    def _run_phase(self, dt):
        remaining = dt
        while remaining > 1e-9 and self.phase != "idle":
            duration = PHASE_SECONDS[self.phase]
            step = min(remaining, duration - self.phase_elapsed)
            self.phase_elapsed += step
            remaining -= step
            t = min(1.0, self.phase_elapsed / duration)
            s = t * t * (3.0 - 2.0 * t)
            target = self._target(self.phase)
            start = self.phase_start
            self.arm = angle_delta(0.0, start[0] + angle_delta(start[0], target[0]) * s)
            self.boom = start[1] + (target[1] - start[1]) * s
            self.stick = start[2] + (target[2] - start[2]) * s
            self.bucket = start[3] + (target[3] - start[3]) * s
            if self.phase_elapsed >= duration - 1e-9:
                self._finish_phase()

    def _finish_phase(self):
        if self.phase == "to_dig":
            self._begin("dig")
        elif self.phase == "dig":
            fill = 0.5 + 0.5 * self._hydraulic_eff()
            self.load = min(BUCKET_VOLUME * fill, self.dig_volume)
            self.dig_volume = max(0.0, self.dig_volume - self.load)
            self._begin("to_dump")
        elif self.phase == "to_dump":
            self._begin("release")
        elif self.phase == "release":
            self.dump_volume += self.load
            self.load = 0.0
            self.cycles += 1
            if self.dig_volume <= 1e-9:
                self.dig_volume = 0.0
                self.task_status = "completed"
                self._begin("stow")
            else:
                self._begin("to_dig")
        else:
            self.phase = "idle"

    def control(self, data):
        if not isinstance(data, dict):
            raise ValueError("Expected a JSON object")
        for key in ("deadman", "estop", "reset"):
            if not isinstance(data.get(key), bool):
                raise ValueError("{} must be a boolean".format(key))
        axes = []
        for key in ("forward", "turn", "boom"):
            value = data.get(key)
            if isinstance(value, bool) or not isinstance(value, (int, float)):
                raise ValueError("{} must be a number".format(key))
            if not -1 <= value <= 1 or not math.isfinite(value):
                raise ValueError("{} must be finite and between -1 and 1".format(key))
            axes.append(float(value))
        with self.lock:
            now = self.clock()
            self._advance(now)
            if data["estop"]:
                self.estop = True
                if self.task_status == "running":
                    self.task_status = "paused"
            elif data["reset"] and not data["deadman"]:
                self.estop = False
            self.heartbeat = now
            manual = (data["deadman"] and not self.estop and not data["reset"]
                      and self.task_status not in ("running", "paused") and self.phase == "idle")
            if manual:
                self.forward, self.turn, self.boom_input = axes
                self.deadline = now + WATCHDOG_SECONDS
            else:
                self.forward = self.turn = self.boom_input = 0.0
                self.deadline = now
            return self._snapshot(now)

    def state(self):
        with self.lock:
            now = self.clock()
            self._advance(now)
            return self._snapshot(now)

    def task(self, data):
        if not isinstance(data, dict) or data.get("action") not in ("plan", "start", "cancel"):
            raise ValueError("Expected task action: plan, start, or cancel")
        with self.lock:
            now = self.clock()
            self._advance(now)
            getattr(self, "_" + data["action"])(data, now)
            return self._snapshot(now)

    def set_fault(self, data):
        if not isinstance(data, dict):
            raise ValueError("Expected a JSON object")
        system = data.get("system")
        severity = data.get("severity")
        if system not in FAULT_SYSTEMS + ("all",):
            raise ValueError("system must be one of: all, " + ", ".join(FAULT_SYSTEMS))
        if isinstance(severity, bool) or not isinstance(severity, (int, float)) \
                or not math.isfinite(severity) or not 0 <= severity <= 1:
            raise ValueError("severity must be between 0 and 1")
        with self.lock:
            now = self.clock()
            self._advance(now)
            for name in (FAULT_SYSTEMS if system == "all" else (system,)):
                self.faults[name] = float(severity)
            return self._snapshot(now)

    def _diagnostics(self):
        def resistance(eff):
            return (1.0 / eff - 1.0) * 100.0

        left = resistance(self._track_eff("left_track"))
        right = resistance(self._track_eff("right_track"))
        hydraulic = resistance(self._hydraulic_eff())
        alerts = []
        if self.faults["drivetrain"] >= 0.1 and abs(left - right) < 15.0 and min(left, right) >= 10.0:
            alerts.append("Drivetrain drag: both tracks need {:.0f}% more torque".format(min(left, right)))
        else:
            if left >= 10.0:
                alerts.append("Left track resistance +{:.0f}%".format(left))
            if right >= 10.0:
                alerts.append("Right track resistance +{:.0f}%".format(right))
        if hydraulic >= 10.0:
            alerts.append("Hydraulic response degraded: cycles take {:.0f}% longer".format(hydraulic))
        return " | ".join(alerts)

    def _plan(self, data, now):
        if self.task_status in ("running", "paused"):
            raise ValueError("Cancel the active dig before choosing a new zone")
        if self.phase != "idle":
            raise ValueError("Wait for the arm to stow")
        coordinates = []
        for key in ("x", "z"):
            value = data.get(key)
            if isinstance(value, bool) or not isinstance(value, (int, float)):
                raise ValueError("{} must be a number".format(key))
            if not math.isfinite(value) or abs(value) > SITE_LIMIT:
                raise ValueError("Choose a zone inside the site boundary")
            coordinates.append(float(value))
        x, z = coordinates
        dump_x = x + DUMP_OFFSET if x + DUMP_OFFSET <= SITE_LIMIT else x - DUMP_OFFSET
        self.dig = (x, z)
        self.dump = (dump_x, z)
        self.dig_volume = PILE_VOLUME
        self.dump_volume = 0.0
        self.load = 0.0
        self.cycles = 0
        self.task_status = "ready"

    def _distance(self, point):
        return math.hypot(point[0] - self.x, point[1] - self.z)

    def _start(self, data, now):
        if self.task_status in ("unassigned", "completed"):
            raise ValueError("Select a dig zone first")
        if self.task_status == "running":
            raise ValueError("Dig is already running")
        if self.estop:
            raise ValueError("Reset the E-stop first")
        if self.task_status == "paused":
            self.task_status = "running"
            return
        if self.phase != "idle":
            raise ValueError("Wait for the arm to stow")
        if now < self.deadline:
            raise ValueError("Release controls before starting")
        if any(not MIN_REACH <= self._distance(p) <= MAX_REACH for p in (self.dig, self.dump)):
            raise ValueError("Drive within {:.0f}-{:.0f} m of both zones".format(MIN_REACH, MAX_REACH))
        self.task_status = "running"
        self._begin("to_dig")

    def _cancel(self, data, now):
        if self.task_status not in ("running", "paused"):
            raise ValueError("No active dig to cancel")
        self.dig_volume += self.load
        self.load = 0.0
        self.task_status = "ready"
        self._begin("stow")

    def _snapshot(self, now):
        left_cmd = self.forward + self.turn
        right_cmd = self.forward - self.turn
        left_eff = self._track_eff("left_track")
        right_eff = self._track_eff("right_track")
        hydraulic_eff = self._hydraulic_eff()
        commanded = (left_cmd + right_cmd) / 2.0 * 1.5
        actual = (left_cmd * left_eff + right_cmd * right_eff) / 2.0 * 1.5
        if self.phase != "idle" and not self.estop and self.task_status != "paused":
            hydraulic_load = PHASE_LOAD[self.phase]
        else:
            hydraulic_load = 5.0 + 40.0 * abs(self.boom_input)
        return {
            "fault_left_track": self.faults["left_track"],
            "fault_right_track": self.faults["right_track"],
            "fault_hydraulics": self.faults["hydraulics"],
            "fault_drivetrain": self.faults["drivetrain"],
            "torque_left": min(100.0, 45.0 * abs(left_cmd) / left_eff),
            "torque_right": min(100.0, 45.0 * abs(right_cmd) / right_eff),
            "hydraulic_load": min(100.0, hydraulic_load / hydraulic_eff),
            "commanded_speed": commanded, "actual_speed": actual,
            "alert": self._diagnostics(),
            "x": self.x, "z": self.z, "yaw": self.yaw, "arm": self.arm,
            "boom": self.boom, "stick": self.stick, "bucket": self.bucket,
            "forward": self.forward, "turn": self.turn, "estop": self.estop,
            "command_live": now < self.deadline,
            "task_status": self.task_status, "phase": self.phase,
            "autonomy_live": (self.phase != "idle" and not self.estop
                              and self.task_status != "paused"
                              and now < self.heartbeat + LINK_TIMEOUT_SECONDS),
            "dig_x": self.dig[0], "dig_z": self.dig[1],
            "dump_x": self.dump[0], "dump_z": self.dump[1],
            "zone_radius": ZONE_RADIUS, "site_limit": SITE_LIMIT,
            "dig_volume": self.dig_volume, "dump_volume": self.dump_volume,
            "pile_volume": PILE_VOLUME, "load": self.load, "cycles": self.cycles,
            "dig_distance": self._distance(self.dig), "dump_distance": self._distance(self.dump),
            "min_reach": MIN_REACH, "max_reach": MAX_REACH,
        }


simulator = Simulator()
fleet = Fleet()


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_request(self, code="-", size="-"):
        if isinstance(code, int) and code >= 400:
            super().log_request(code, size)

    def _reply(self, status, data):
        payload = json.dumps(data, allow_nan=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(payload)
        self.close_connection = True

    def _allowed(self):
        port = self.server.server_port
        return (self.headers.get("Host") in ("127.0.0.1:{}".format(port),
                                              "localhost:{}".format(port))
                and "Origin" not in self.headers)

    def do_GET(self):
        if not self._allowed():
            self._reply(403, {"error": "Forbidden"})
            return
        if self.path == "/fleet":
            self._reply(200, fleet.state())
            return
        if self.path != "/state":
            self._reply(404, {"error": "Not found"})
            return
        self._reply(200, simulator.state())

    def do_POST(self):
        if not self._allowed():
            self._reply(403, {"error": "Forbidden"})
            return
        if self.path not in ("/control", "/task", "/fault", "/fleet/job", "/fleet/fault", "/fleet/plan",
                             "/fleet/validate-plan", "/fleet/manual"):
            self._reply(404, {"error": "Not found"})
            return
        if self.headers.get("Content-Type") != "application/json":
            self._reply(415, {"error": "Expected application/json"})
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            self._reply(400, {"error": "Invalid Content-Length"})
            return
        if length <= 0 or length > 1024:
            self._reply(400, {"error": "Invalid body length"})
            return
        try:
            data = json.loads(self.rfile.read(length))
            handler = {"/control": simulator.control, "/task": simulator.task,
                       "/fault": simulator.set_fault,
                       "/fleet/job": fleet.job, "/fleet/fault": fleet.fault, "/fleet/plan": fleet.plan,
                       "/fleet/manual": fleet.manual_control,
                       "/fleet/validate-plan": fleet.validate_plan}[self.path]
            state = handler(data)
        except (ValueError, UnicodeDecodeError) as exc:
            self._reply(400, {"error": str(exc)})
            return
        self._reply(200, state)


if __name__ == "__main__":
    print("TerraOps SIMULATION ONLY: http://{}:{}".format(HOST, PORT), flush=True)
    ThreadingHTTPServer((HOST, PORT), Handler).serve_forever()
