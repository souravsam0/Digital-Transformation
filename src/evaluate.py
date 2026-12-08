"""Run the paired policy experiment and build a self-contained replay."""
import argparse
import csv
import json
import random
from pathlib import Path
from statistics import mean, stdev

import simulate_shift as station

ROOT = Path(__file__).resolve().parent.parent
POLICIES = ("Baseline", "Twin-assisted")


def run(seed, drift, interval, policy, record=False):
    sensor = random.Random(seed)
    expected = station.twin_prediction(station.VALVE_OPEN_S)
    end = station.SHIFT_HOURS * 3600
    count = scrap = downtime = false_pauses = streak = affected = repairs = 0
    restart = 0
    cleared = False
    delay = None
    trace = []
    for t in range(station.CYCLE_S, end + 1, station.CYCLE_S):
        noise = sensor.gauss(0, station.SENSOR_SD_ML)  # Same draw at each clock tick in both policies.
        if t <= restart:
            continue
        faulty = drift > 0 and t > station.FAULT_START_S and not cleared
        if faulty:
            affected += 1
        actual = max(0, station.NOMINAL_FLOW_ML_S * station.VALVE_OPEN_S - (affected * drift if faulty else 0))
        reading = actual + noise
        count += 1
        scrap += abs(actual - station.TARGET_ML) > station.TOLERANCE_ML
        streak = streak + 1 if expected - reading > station.ALERT_GAP_ML else 0
        inspection = count % interval == 0 and abs(reading - station.TARGET_ML) > station.TOLERANCE_ML
        alert = policy == "Twin-assisted" and streak >= station.ALERT_STREAK
        event = ""
        if inspection or alert:
            event = "Twin alert" if alert else "Inspection failure"
            repairs += 1
            restart = min(end, t + station.REPAIR_S)
            downtime += restart - t
            streak = 0
            if faulty:
                cleared = True
                delay = t - station.FAULT_START_S
            else:
                false_pauses += 1
        if record:
            trace.append([t, round(reading, 4), event])
    result = dict(seed=seed, drift_ml=drift, interval=interval, policy=policy, filled=count,
                  scrap=scrap, scrap_pct=100*scrap/count, downtime_min=downtime/60,
                  acceptable=count-scrap, delay_s=delay, pauses=repairs, false_pauses=false_pauses)
    return result, trace


def save_csv(path, rows):
    with path.open("w", newline="", encoding="utf-8") as out:
        writer = csv.DictWriter(out, fieldnames=rows[0])
        writer.writeheader()
        writer.writerows(rows)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-dir", type=Path, default=ROOT / "outputs")
    out = parser.parse_args().output_dir
    out.mkdir(parents=True, exist_ok=True)
    demo = {}
    headline = []
    for policy in POLICIES:
        result, trace = run(station.DEFAULT_SEED, station.DRIFT_ML_PER_BOTTLE, station.INSPECTION_INTERVAL, policy, True)
        healthy, _ = run(station.DEFAULT_SEED, 0, station.INSPECTION_INTERVAL, policy)
        result["healthy_false_pauses"] = healthy["false_pauses"]
        headline.append(result)
        demo[policy] = dict(result=result, trace=trace)
    save_csv(out / "comparison.csv", headline)
    trials = [run(s, rate, interval, policy)[0] for s in range(100, 110)
              for rate in (0, 0.05, station.DRIFT_ML_PER_BOTTLE, 0.5)
              for interval in (10, station.INSPECTION_INTERVAL, 60) for policy in POLICIES]
    save_csv(out / "sensitivity.csv", trials)
    calibration = station.simulate_shift(17)
    errors = [b.expected_fill_ml - b.measured_fill_ml for b in calibration]
    print(f"Independent healthy calibration: mean gap {mean(errors):.3f} mL, SD {stdev(errors):.3f} mL; prescribed threshold {station.ALERT_GAP_ML} mL.")
    settings = dict(onset=station.FAULT_START_S, target=station.TARGET_ML,
                    expected=station.twin_prediction(station.VALVE_OPEN_S), tolerance=station.TOLERANCE_ML,
                    repair=station.REPAIR_S, end=station.SHIFT_HOURS*3600)
    template = (ROOT / "templates" / "replay.html").read_text(encoding="utf-8")
    (out / "dashboard.html").write_text(template.replace("__DATA__", json.dumps(demo)).replace("__SETTINGS__", json.dumps(settings)), encoding="utf-8")
    for row in headline:
        print(f"{row['policy']}: {row['scrap']} scrap, {row['downtime_min']} min paused, {row['acceptable']} acceptable, {row['delay_s']} s delay")
    print(f"Open {out / 'dashboard.html'} for replay.")


if __name__ == "__main__":
    main()
