"""Simulate an eight-hour bottle-filling shift under healthy or drifting flow."""

import argparse
import csv
from dataclasses import astuple, dataclass, fields
from pathlib import Path
import random

from matplotlib.backends.backend_agg import FigureCanvasAgg
from matplotlib.figure import Figure


SHIFT_HOURS = 8
CYCLE_S = 5
VALVE_OPEN_S = 2
NOMINAL_FLOW_ML_S = 250
TARGET_ML = 500
TOLERANCE_ML = 5
SENSOR_SD_ML = 1
DEFAULT_SEED = 42
FAULT_START_S = 2 * 3600
DRIFT_ML_PER_BOTTLE = 0.2
INSPECTION_INTERVAL = 30
REPAIR_S = 120
ALERT_GAP_ML = 3
ALERT_STREAK = 3


@dataclass(frozen=True)
class Bottle:
    bottle_id: int
    elapsed_s: int
    actual_fill_ml: float
    measured_fill_ml: float
    expected_fill_ml: float


def twin_prediction(valve_open_s: float) -> float:
    """Predict fill using the valve command and the healthy flow calibration."""
    return NOMINAL_FLOW_ML_S * valve_open_s


def simulate_shift(seed: int, scenario: str = "healthy") -> list[Bottle]:
    """Record a bottle at each completed cycle, including the shift boundary."""
    sensor = random.Random(seed)
    if scenario not in ("healthy", "drift"):
        raise ValueError(f"Unknown scenario: {scenario}")
    commanded_open_s = VALVE_OPEN_S
    nominal_fill = NOMINAL_FLOW_ML_S * commanded_open_s
    bottles = []
    for elapsed_s in range(CYCLE_S, SHIFT_HOURS * 3600 + 1, CYCLE_S):
        # The bottle completing at fault onset was filled during the previous cycle.
        affected_bottles = max(0, (elapsed_s - FAULT_START_S) // CYCLE_S) if scenario == "drift" else 0
        actual_fill = max(0.0, nominal_fill - affected_bottles * DRIFT_ML_PER_BOTTLE)
        reading = actual_fill + sensor.gauss(0, SENSOR_SD_ML)
        bottles.append(Bottle(elapsed_s // CYCLE_S, elapsed_s, actual_fill, reading,
                              twin_prediction(commanded_open_s)))
    return bottles


def write_csv(bottles: list[Bottle], path: Path) -> None:
    with path.open("w", newline="", encoding="utf-8") as stream:
        writer = csv.writer(stream)
        writer.writerow(field.name for field in fields(Bottle))
        writer.writerows(astuple(bottle) for bottle in bottles)


def plot_shift(bottles: list[Bottle], seed: int, path: Path) -> None:
    figure = Figure(figsize=(11, 5.5), layout="constrained", facecolor="white")
    FigureCanvasAgg(figure)
    ax = figure.subplots()
    lower = TARGET_ML - TOLERANCE_ML
    upper = TARGET_ML + TOLERANCE_ML
    ax.axhspan(lower, upper, color="#f1f7f6", zorder=0)
    ax.scatter(
        [b.elapsed_s / 3600 for b in bottles],
        [b.measured_fill_ml for b in bottles],
        s=5, alpha=0.48, linewidths=0, color="#116c83", label="Measured fill",
    )
    ax.axhline(TARGET_ML, color="#253543", lw=1.4, label=f"Target  {TARGET_ML} mL")
    for limit in (lower, upper):
        ax.axhline(
            limit, color="#aa4b23", ls="--", lw=1.4,
            label=f"Limits  {lower} and {upper} mL" if limit == lower else None,
        )
    ax.set(xlim=(0, SHIFT_HOURS), xticks=range(SHIFT_HOURS + 1),
           xlabel="Hours since shift start", ylabel="Fill volume (mL)")
    ax.set_title("Healthy bottle-filling shift", loc="left", fontsize=19, pad=32)
    ax.text(0, 1.02, f"{len(bottles):,} bottles   /   {CYCLE_S} s per cycle   /   Seed {seed}",
            transform=ax.transAxes, color="#48606b", fontsize=10)
    ax.spines[["top", "right"]].set_visible(False)
    ax.legend(loc="upper center", bbox_to_anchor=(0.5, -0.15), ncols=3, frameon=False,
              markerscale=2)
    figure.savefig(path, dpi=150)


def plot_drift(bottles: list[Bottle], seed: int, path: Path) -> None:
    figure = Figure(figsize=(11, 7.5), layout="constrained", facecolor="white")
    FigureCanvasAgg(figure)
    overview, detail = figure.subplots(2, 1)
    figure.suptitle("Bottle-filling digital twin  |  Flow loss at hour 2",
                    fontsize=18, fontweight="bold")

    def draw_series(ax, samples, times, fault_time, dot_size):
        ax.scatter(times, [b.measured_fill_ml for b in samples], s=dot_size,
                   alpha=0.72, linewidths=0, color="#116c83", label="Measured fill")
        ax.plot(times, [b.expected_fill_ml for b in samples], lw=1.7,
                color="#253543", label="Twin prediction")
        ax.axvline(fault_time, color="#a14018", ls="--", lw=1.5, label="Fault begins")
        ax.spines[["top", "right"]].set_visible(False)
        ax.set_ylabel("Fill volume (mL)")
        ax.grid(axis="y", alpha=0.17)
        ax.set_axisbelow(True)

    draw_series(overview, bottles, [b.elapsed_s / 3600 for b in bottles],
                FAULT_START_S / 3600, 4)
    overview.set(xlim=(0, SHIFT_HOURS), xticks=range(SHIFT_HOURS + 1),
                 xlabel="Hours since shift start")
    overview.set_title(f"Full shift   /   {len(bottles):,} bottles   /   Seed {seed}", loc="left")
    overview.legend(loc="center left", frameon=True)

    samples = [b for b in bottles if -120 <= b.elapsed_s - FAULT_START_S <= 300]
    minutes = [(b.elapsed_s - FAULT_START_S) / 60 for b in samples]
    draw_series(detail, samples, minutes, 0, 20)
    lower, upper = TARGET_ML - TOLERANCE_ML, TARGET_ML + TOLERANCE_ML
    detail.axhspan(lower, upper, color="#eff6f3", zorder=-1)
    for limit in (lower, upper):
        detail.axhline(limit, color="#70867e", ls=":", lw=1.3)
    detail.set(xlim=(-2, 5), xticks=range(-2, 6), xlabel="Minutes relative to fault onset")
    detail.set_title(f"At fault onset   /   Shaded band: {lower}–{upper} mL tolerance", loc="left")
    figure.savefig(path, dpi=150)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scenario", choices=["healthy", "drift"], default="healthy")
    parser.add_argument("--seed", type=int, default=DEFAULT_SEED,
                        help="Sensor noise seed (default: 42)")
    parser.add_argument("--output-dir", type=Path,
                        default=Path(__file__).resolve().parent.parent / "outputs",
                        help="Destination for the CSV and PNG (default: outputs in repo root)")
    args = parser.parse_args()
    bottles = simulate_shift(args.seed, args.scenario)
    args.output_dir.mkdir(parents=True, exist_ok=True)
    csv_path = args.output_dir / f"{args.scenario}_shift.csv"
    plot_path = args.output_dir / f"{args.scenario}_shift.png"
    write_csv(bottles, csv_path)
    if args.scenario == "drift":
        plot_drift(bottles, args.seed, plot_path)
    else:
        plot_shift(bottles, args.seed, plot_path)
    print(f"{len(bottles):,} bottles in {SHIFT_HOURS} hours (seed {args.seed}).")
    print(f"Measurements: {csv_path}\nPlot: {plot_path}")


if __name__ == "__main__":
    main()
