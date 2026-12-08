# Bottle-Filling Station Digital Twin (`DT_1.0`)

A physics-based **Digital Twin Proof-of-Concept (PoC)** for predictive flow-loss detection on an automated 500 mL bottle-filling line. By pairing an independent nominal flow model (`250 mL/s × 2 s = 500 mL`) with a 3-consecutive-reading residual detector (`> 3 mL` below prediction), the twin detects gradual valve drift **before** bottles leave the `495–505 mL` tolerance band.

---

## Key Results

| Benchmark / Metric | Baseline (30-Bottle Inspection) | Twin-Assisted | Impact |
| :--- | :---: | :---: | :---: |
| **Seed-42 Scrap** (`0.2 mL/bottle` drift) | `5` bottles | **`0` bottles** | **`-100%` scrap** |
| **Seed-42 Detection Delay** | `150 s` | **`85 s`** | **`-43.3%` faster** |
| **Seed-42 Acceptable Output** | `5,731` bottles | **`5,736` bottles** | **`+5` bottles** |
| **120-Trial Sensitivity Sweep** (`90` faulty pairs) | `2,010` total scrap | **`7` total scrap** | **`99.65%` scrap reduction** |
| **Healthy Control False Pauses** (`30` pairs + seed 17) | `0` | **`0`** | **Zero nuisance stops** |

Full analysis and business impact are documented in [`docs/Project_Report.md`](docs/Project_Report.md).

---

## Repository Structure

```text
DT_1.0/
├── src/
│   ├── simulate_shift.py      # Station physics, digital twin model, & shift CSV/PNG generator
│   ├── evaluate.py            # Paired policy evaluator, 120-trial sweep, & replay builder
│   └── live_station.py        # Real-time 5s HTTP JSON telemetry server (/state)
├── tests/
│   └── test_evaluate.py       # Policy & shift-slot conservation regression tests
├── templates/
│   └── replay.html            # Offline replay dashboard HTML/SVG template
├── unity/
│   ├── StationView.cs         # Unity 3D station (Standalone & LivePython polling)
│   └── live_link/
│       ├── StationView_dashboard.cs  # Unity 3D station + HTTP telemetry server (:8001)
│       └── replay.html               # Live Unity telemetry browser dashboard
├── outputs/                   # Generated CSVs, plots, and offline replay dashboard
├── docs/                      # Project brief, reference PDF, and final Project Report
├── requirements.txt
└── README.md
```

---

## Quickstart

### 1. Install Dependencies
With **Python 3.13** installed:

```bash
python -m pip install -r requirements.txt
```

### 2. Run the Paired Policy Experiment & Build the Replay Dashboard
```bash
python src/evaluate.py
```
- Generates `outputs/comparison.csv`, `outputs/sensitivity.csv`, and `outputs/dashboard.html`.
- Open `outputs/dashboard.html` in any browser to replay the seed-42 fault onset, switch between **Baseline** and **Twin-assisted** at the same timestamp, and inspect shift KPIs offline.

### 3. Generate Reference Shift Data & Plots
```bash
# Healthy 8-hour reference shift (5,760 bottles)
python src/simulate_shift.py

# Drift fault shift (0.2 mL/bottle flow loss starting at 02:00:00)
python src/simulate_shift.py --scenario drift
```
- Outputs `outputs/healthy_shift.csv` / `.png` and `outputs/drift_shift.csv` / `.png`.
- Use `--seed <N>` and `--output-dir <path>` to save additional realizations without overwriting defaults.

### 4. Run Automated Regression Tests
```bash
python -m unittest discover -s tests -v
```

### 5. Run Real-Time Telemetry & 3D Unity View
Start the live 5-second station server:
```bash
python src/live_station.py --policy twin
```
- Serves live JSON state at `http://127.0.0.1:8000/state` (add `--full-shift` to start from bottle 1 instead of 10 seconds before fault onset).
- Attach `unity/StationView.cs` in Unity (`LivePython` mode) to visualize the live stream, or use `unity/live_link/StationView_dashboard.cs` + `unity/live_link/replay.html` for the direct Unity-to-browser telemetry bridge on port `8001`.

---

## Shift & Twin Model Summary

- **Shift Cadence:** 8 hours (`28,800 s`), 1 bottle every `5 s` (`5,760` cycle slots).
- **Nominal Fill:** `250 mL/s × 2 s = 500 mL` (acceptable tolerance: `495–505 mL`).
- **Sensor Noise:** Independent zero-mean Gaussian noise with `SD = 1 mL` per reading.
- **Fault Model:** Flow loss begins at `02:00:00` (`7,200 s`, after bottle `1,440`) at `0.2 mL/bottle`.
- **Intervention:** Baseline pauses on a failed inspection (`|measured - 500| > 5 mL` every `30` bottles). The Digital Twin pauses after `3` consecutive readings with `expected - measured > 3 mL`. Each pause takes `120 s`, resets the detector, and restores nominal flow.
