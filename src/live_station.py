"""Watch a bottle every five seconds. Run with python live_station.py."""
import argparse
import json
import random
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import simulate_shift as model


def cycles(policy, seed=model.DEFAULT_SEED, drift=model.DRIFT_ML_PER_BOTTLE):
    """Advance by one station tick per yield, including ticks spent in repair."""
    sensor = random.Random(seed)
    expected = model.twin_prediction(model.VALVE_OPEN_S)
    count = affected = streak = repair_until = 0
    repaired = False
    measured = None
    for t in range(model.CYCLE_S, model.SHIFT_HOURS * 3600 + 1, model.CYCLE_S):
        noise = sensor.gauss(0, model.SENSOR_SD_ML)
        new_bottle = t > repair_until
        event = ""
        if new_bottle:
            faulty = t > model.FAULT_START_S and not repaired and drift > 0
            if faulty:
                affected += 1
            actual = max(0, expected - affected * drift) if faulty else expected
            measured = actual + noise
            count += 1
            streak = streak + 1 if expected - measured > model.ALERT_GAP_ML else 0
            if policy == "twin" and streak >= model.ALERT_STREAK:
                event = "TWIN ALERT"
            elif count % model.INSPECTION_INTERVAL == 0 and abs(measured - model.TARGET_ML) > model.TOLERANCE_ML:
                event = "Inspection failure"
            if event:
                repair_until = t + model.REPAIR_S
                repaired = repaired or faulty
        else:
            streak = 0
            if t == repair_until:
                event = "Repair complete"
        yield dict(elapsed_s=t, bottle_id=count, new_bottle=new_bottle,
                   expected_fill_ml=expected, measured_fill_ml=measured,
                   low_streak=streak, status="repair" if t < repair_until else "running",
                   repair_remaining_s=max(0, repair_until - t), event=event)


class StateHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/state":
            self.send_error(404)
            return
        payload = self.server.latest
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *args):
        pass


def display(state):
    t = state["elapsed_s"]
    clock = f"{t // 3600:02}:{t // 60 % 60:02}:{t % 60:02}"
    if state["new_bottle"]:
        detail = (f"Bottle {state['bottle_id']} | expected {state['expected_fill_ml']:.1f} mL"
                  f" | measured {state['measured_fill_ml']:.3f} mL | low streak {state['low_streak']}")
    else:
        detail = f"No bottle | repair remaining {state['repair_remaining_s']} s"
    print(f"{clock} | {detail} | {state['event']}".rstrip(" |"), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full-shift", action="store_true", help="Start at the first bottle")
    parser.add_argument("--policy", choices=["twin", "baseline"], default="twin")
    parser.add_argument("--port", type=int, default=8000)
    args = parser.parse_args()
    stream = cycles(args.policy)
    start = 0 if args.full_shift else model.FAULT_START_S - 10
    first = next(state for state in stream if state["elapsed_s"] >= start)
    try:
        server = ThreadingHTTPServer(("127.0.0.1", args.port), StateHandler)
    except OSError as exc:
        parser.exit(1, f"Could not open the local server: {exc}. Try --port 8001.\n")
    with server:
        server.latest = json.dumps(first).encode()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        print(f"Policy: {args.policy} | http://127.0.0.1:{server.server_port}/state | Ctrl+C to stop", flush=True)
        display(first)
        deadline = time.monotonic()
        try:
            for state in stream:
                deadline += model.CYCLE_S
                time.sleep(max(0, deadline - time.monotonic()))
                server.latest = json.dumps(state).encode()
                display(state)
        except KeyboardInterrupt:
            print("Station stopped.")
        finally:
            server.shutdown()


if __name__ == "__main__":
    main()
