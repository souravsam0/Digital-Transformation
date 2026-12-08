# Bottle-Filling Station Digital Twin: Project Report

**Project:** `DT_1.0` — Predictive Flow-Loss Detection for an Automated Bottle-Filling Line  
**Submitted By:**  
1. Sourav Kumar Samant (`263200122`)  
2. Tejasva Ukey (`263200123`)  

**Scope:** Problem Definition, Solution Architecture, Experimental Verification, and Business Impact Analysis  

---

## 1. Executive Summary

Automated high-speed bottling lines rely on periodic manual or sampled quality checks that detect gradual equipment degradation only after defective units have already been filled. In this project, we designed, simulated, and evaluated a **physics-based Digital Twin** for a 500 mL bottle-filling station operating over an 8-hour production shift (5,760 cycle slots at 5 seconds per bottle).

By running an independent virtual prediction (`nominal flow × valve-open time = 500 mL`) alongside every sensor measurement and triggering a recalibration stop after **3 consecutive readings more than 3 mL below prediction**, the twin-assisted policy catches gradual valve flow loss **while bottles are still inside the 495–505 mL tolerance band**:

- **Matched Benchmark (Seed 42, 0.2 mL/bottle drift, 30-bottle inspection):** Detection delay dropped by **43.3%** (`150 s` → `85 s`), scrap fell from **5 bottles to 0** (`100%` reduction), acceptable output rose from **5,731 to 5,736 bottles**, and both policies incurred identical repair downtime (`2.0 min`) with **0 false pauses** on a fault-free shift.
- **Multi-Scenario Sensitivity Sweep (120 paired trials / 240 runs):** Across 10 random seeds (`100–109`), 4 drift rates (`0, 0.05, 0.2, 0.5 mL/bottle`), and 3 inspection intervals (`10, 30, 60 bottles`), the twin-assisted policy **outperformed Baseline in 81 pairs and tied in 39** (never losing once), reducing total scrap across the 90 faulty trials from **2,010 bottles to 7 bottles (99.65% reduction)** with **0 false interventions** across all 240 runs.

---

## 2. Problem Statement & Operational Context

### 2.1 Process & Station Parameters
As specified in `Bottle-filling station brief.docx` and implemented in `simulate_shift.py`, the physical station operates under the following parameters:

| Parameter | Value | Operational Meaning |
| :--- | :--- | :--- |
| Shift Duration (`SHIFT_HOURS`) | `8 hours` (`28,800 s`) | `5,760` total cycle slots |
| Cycle Time (`CYCLE_S`) | `5 s` | 1 bottle completed every 5 seconds |
| Commanded Valve Open (`VALVE_OPEN_S`) | `2 s` | Dispense duration per bottle |
| Nominal Flow Rate (`NOMINAL_FLOW_ML_S`) | `250 mL/s` | Healthy valve flow calibration |
| Target Fill & Tolerance (`TARGET_ML ± TOLERANCE_ML`) | `500 ± 5 mL` | Acceptable actual fill: `495–505 mL` |
| Sensor Noise (`SENSOR_SD_ML`) | `1.0 mL` SD | Zero-mean Gaussian measurement noise |
| Periodic Inspection (`INSPECTION_INTERVAL`) | `30 bottles` (`150 s`) | Baseline quality check cadence |
| Fault Onset (`FAULT_START_S`) | `02:00:00` (`7,200 s`) | Occurs after bottle `1,440` completes |
| Flow-Loss Drift (`DRIFT_ML_PER_BOTTLE`) | `0.2 mL/bottle` | Linear degradation per filled bottle |
| Repair Downtime (`REPAIR_S`) | `120 s` (`2.0 min`) | Pause to recalibrate and restore flow |

### 2.2 The Detection Gap in Traditional Sampling
Under normal healthy operation (`outputs/healthy_shift.csv`, `n = 5,760`, seed `42`), measured fills remain centered on target (`mean = 499.9912 mL`, `SD = 0.9988 mL`, range `496.063–503.752 mL`) with `0` sensor excursions outside `495–505 mL`.

When a flow-loss fault begins at `02:00:00`:
- **If left uncorrected** (`outputs/drift_shift.csv`), actual fill drops linearly from `500.0 mL` to `0.0 mL` after 2,500 affected bottles (`1,821` bottles receive `0 mL`), resulting in **4,295 scrap bottles (74.57% of the shift)** and a final measured reading of `-1.692 mL` due to sensor noise.
- **Under Baseline periodic inspection** (checking every 30th bottle against `±5 mL`), a slow drift does not fail inspection until an inspected bottle happens to coincide with an out-of-tolerance reading. At `0.2 mL/bottle` drift, actual fill crosses below `495.0 mL` on bottle `1,466` (`02:02:10`), producing **5 scrap bottles** before the 30-bottle inspection at `02:02:30` (`150 s` delay) catches it. At wider intervals (`60` bottles) or slower drift (`0.05 mL/bottle`), Baseline allows up to **50–80 scrap bottles** in a single fault event.

---

## 3. Solution Architecture & Implementation

### 3.1 System Architecture
The solution separates the **physical/simulated plant**, the **digital twin residual detector**, the **paired policy evaluator**, and the **operator visualization layer** (both offline browser replay and real-time 3D Unity view):

```mermaid
flowchart LR
    CMD["Valve Command (2 s)"] --> PLANT["Physical / Simulated Station<br/>(simulate_shift.py / live_station.py)"]
    CMD --> TWIN["Digital Twin Model<br/>twin_prediction = 250 mL/s × 2 s = 500 mL"]
    PLANT -->|"Measured Volume + Gaussian Noise (SD 1 mL)"| RES["Residual Monitor<br/>gap = expected - measured"]
    TWIN -->|"Expected Volume (500 mL)"| RES
    RES -->|"3 consecutive gaps > 3 mL"| ALERT["TWIN ALERT → 120 s Valve Recalibration"]
    PLANT -->|"Every Nth Bottle: |measured - 500| > 5 mL"| INSP["Baseline Inspection → 120 s Recalibration"]
    ALERT --> EVAL["Paired Evaluator & Sensitivity Suite<br/>(evaluate.py → comparison.csv, sensitivity.csv)"]
    INSP --> EVAL
    EVAL --> DASH["Offline Replay Dashboard<br/>(replay.html → outputs/dashboard.html)"]
    PLANT -->|"HTTP JSON GET /state (every 5 s)"| UNITY["3D Station Twin & Simulator<br/>(StationView.cs — Unity / WebGL)"]
```

### 3.2 Core Components

1. **Physical Simulation & Twin Model (`simulate_shift.py`)**
   - `twin_prediction(valve_open_s)` computes nominal expected volume (`NOMINAL_FLOW_ML_S * valve_open_s = 500 mL`) completely independent of fault state or sensor noise.
   - Generates reproducible reference shifts (`healthy_shift.csv`/`.png` and `drift_shift.csv`/`.png`) using `random.Random(seed)` so fault and healthy runs share identical per-tick noise.

2. **Paired Experiment & Calibration Engine (`evaluate.py`)**
   - `run(seed, drift, interval, policy, record=False)` enforces **paired clock-aligned noise draws**: even during the `120 s` repair pause (`24` skipped bottle slots), the PRNG advances on every 5-second tick so both Baseline and Twin-assisted experience identical noise at every post-recovery timestamp.
   - **Twin Alert Logic:** Tracks `low_streak`, incrementing when `expected - reading > 3 mL` (`ALERT_GAP_ML = 3`) and resetting otherwise. Triggering at `ALERT_STREAK = 3` (`3` consecutive readings) rejects isolated `1 mL` SD sensor spikes while catching sustained drift early.
   - **Independent Calibration Check:** Evaluated on healthy seed `17` (`5,760` bottles), yielding a mean residual gap of `0.002 mL` and SD of `0.993 mL`, confirming that a `3 mL` (`~3σ`) single-reading gap sustained over 3 consecutive bottles has negligible false-alarm probability.

3. **Real-Time Telemetry & Interactive Interfaces**
   - **Live HTTP Telemetry (`live_station.py`):** Steps through the shift in real time (`5 s` per tick) and serves live JSON state (`elapsed_s`, `bottle_id`, `expected_fill_ml`, `measured_fill_ml`, `low_streak`, `status`, `repair_remaining_s`, `event`) at `http://127.0.0.1:8000/state`.
   - **Offline Browser Replay (`replay.html` → `outputs/dashboard.html`):** Self-contained HTML/SVG dashboard injected with full shift traces, supporting policy switching (`Baseline` vs. `Twin-assisted`) at the same timestamp, variable playback speed (`1×`, `10×`, `60×`), and a completed-shift KPI table.
   - **Interactive 3D Station (`StationView.cs`):** Unity 3D bottling line featuring animated conveyor slats, translucent glass bottles with rising color-coded liquid, overhead surge tank and actuated nozzle, laser fill scanner, reject diverter arm, 3-tier stack light tower, procedural audio alerts, and both **Live Python** polling and **Standalone/WebGL** interactive simulation modes.

4. **Automated Verification (`test_evaluate.py`)**
   - Regression suite (`python -m unittest test_evaluate -v`) passed `2/2` tests in `0.051 s`, verifying exact seed-42 delays (`150 s` vs. `85 s`), scrap counts (`5` vs. `0`), repair gap (`125 s` between last pre-repair and first post-repair bottle), conservation of shift slots (`filled + downtime_min * 12 == 5760`), and `0` false pauses on healthy control shifts.

---

## 4. Empirical Results & Sensitivity Analysis

### 4.1 Matched Benchmark Comparison (`outputs/comparison.csv`, Seed 42)
Under matched noise (`seed = 42`), `0.2 mL/bottle` drift starting at `02:00:00`, and `30`-bottle periodic inspection:

| KPI | Baseline | Twin-assisted | Delta (Twin vs. Baseline) |
| :--- | :---: | :---: | :---: |
| Filled Bottles | `5,736` | `5,736` | `0` |
| **Scrapped Bottles** | `5` | **`0`** | **`-5` (`-100%`)** |
| **Scrap Rate (%)** | `0.087%` | **`0.000%`** | **`-0.087 pp`** |
| **Acceptable Output (Bottles)** | `5,731` | **`5,736`** | **`+5`** |
| **Detection Delay (s)** | `150 s` | **`85 s`** | **`-65 s` (`-43.3%`)** |
| Downtime (min) | `2.0 min` | `2.0 min` | `0.0 min` |
| Interventions / Pauses | `1` | `1` | `0` |
| False Pauses (Healthy Shift) | `0` | `0` | `0` |

### 4.2 Sensitivity Matrix (`outputs/sensitivity.csv`, 120 Paired Trials)
To ensure results are not tuned to a single seed or drift rate, `evaluate.py` executes 120 paired comparisons (`240` total runs) across **10 seeds (`100–109`)**, **4 drift rates (`0, 0.05, 0.2, 0.5 mL/bottle`)**, and **3 inspection intervals (`10, 30, 60 bottles`)**:

| Drift (`mL/bottle`) | Inspection Interval | Baseline Avg Scrap (Max) | Twin Avg Scrap (Max) | Baseline Avg Delay | Twin Avg Delay | False Pauses (Both) |
| :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `0.00` (Healthy) | `10 / 30 / 60` | `0.0 (0)` | `0.0 (0)` | `None` | `None` | `0` |
| `0.05` | `10` | `5.0 (20)` | **`0.0 (0)`** | `505.0 s` | **`289.5 s`** | `0` |
| `0.05` | `30` | `26.0 (50)` | **`0.0 (0)`** | `630.0 s` | **`289.5 s`** | `0` |
| `0.05` | `60` | `32.0 (80)` | **`0.0 (0)`** | `660.0 s` | **`289.5 s`** | `0` |
| `0.20` | `10` | `9.0 (15)` | **`0.0 (0)`** | `170.0 s` | **`89.5 s`** | `0` |
| `0.20` | `30` | `17.0 (35)` | **`0.0 (0)`** | `210.0 s` | **`89.5 s`** | `0` |
| `0.20` | `60` | `35.0 (35)` | **`0.0 (0)`** | `300.0 s` | **`89.5 s`** | `0` |
| `0.50` | `10` | `7.0 (10)` | **`0.1 (1)`** | `85.0 s` | **`45.0 s`** | `0` |
| `0.50` | `30` | `20.0 (20)` | **`0.3 (2)`** | `150.0 s` | **`46.0 s`** | `0` |
| `0.50` | `60` | `50.0 (50)` | **`0.3 (2)`** | `300.0 s` | **`46.0 s`** | `0` |

**Key Takeaways:**
- **Zero Healthy False Alarms:** Across all `30` healthy pairs (`60` runs at `drift = 0.00`), false pauses were **0** for both policies.
- **Interval Independence:** Because the digital twin inspects *every* bottle continuously, its average detection delay (`289.5 s` at `0.05` drift; `89.5 s` at `0.20` drift) stays consistently fast regardless of whether manual sampling is every `10`, `30`, or `60` bottles.
- **Aggregate Fault Performance (`90` faulty pairs):** Twin-assisted increased acceptable output in **81 pairs**, tied in **39** (including the 30 healthy pairs and 9 fast-sampling pairs where Baseline happened to sample right at the failure boundary), and lost in **0**.

---

## 5. Business Impact Analysis

### 5.1 Yield Protection & Direct Scrap Reduction
Across the `90` simulated fault scenarios in `outputs/sensitivity.csv`:
- **Baseline Total Scrap:** `2,010` bottles (`514,230` acceptable out of `516,240` filled).
- **Twin-Assisted Total Scrap:** `7` bottles (`516,233` acceptable out of `516,240` filled).
- **Net Gain:** **`2,003` defective bottles eliminated (`99.65%` scrap reduction)** and converted directly into sellable output.

Because unit economics vary by product line (beverage, pharmaceutical, or specialty chemical), the financial savings scale directly with per-bottle scrap cost $C_{\text{scrap}}$ (container + liquid + disposal/rework) and gross margin $M_{\text{unit}}$:

$$\text{Value Saved per Fault Event} = \Delta N_{\text{scrap}} \times (C_{\text{scrap}} + M_{\text{unit}})$$

Applying the observed per-shift averages from `outputs/sensitivity.csv` at the standard `30`-bottle inspection interval (`0.20 mL/bottle` drift: `17.0` avg scrap saved per fault; `0.05–0.50` range: `17.0–26.0` avg scrap saved):
- At **$1.50 total scrap + lost margin per bottle**, eliminating `17`–`26` scrap bottles saves **$25.50–$39.00 per fault event** on a single nozzle (`$5`–`$7.50` on the conservative seed-42 run; `$75`–`$120` when avoiding worst-case `50`–`80` bottle excursions).
- Scaled across a **12-head rotary filler** experiencing `2` drift events per line per week (`104` events/year), preventing `17`–`26` scrap bottles per event recovers **1,768–2,704 bottles/year** (**$2,652–$4,056/year** at `$1.50/bottle`, or **$17,680–$27,040/year** for higher-value `$10/bottle` specialty/pharma fills) **with zero additional capital hardware**.

### 5.2 Cost of Downtime & False-Alarm Risk
- **Zero Extra Planned Downtime:** In every faulty trial (`90/90`), both Baseline and Twin-assisted paused exactly once (`2.0 min`, `24` bottle slots), meaning the twin's earlier intervention **shifts** the repair earlier rather than adding extra stops.
- **Zero Nuisance Stops:** With `0` false pauses across all `30` healthy sensitivity pairs and the independent seed-17 calibration check, the `3`-consecutive-bottle rule protects line OEE (Overall Equipment Effectiveness) from sensor-noise trips.
- **Quality Compliance & Brand Risk:** Eliminating under-filled bottles (`0` scrap across all `0.05` and `0.20 mL/bottle` drift trials, and max `2` scrap bottles even at severe `0.50 mL/bottle` drift) drastically lowers the risk of shipping short-fill units to customers—where a single missed batch at `60`-bottle sampling (`35`–`80` defective bottles) costs far more in recalls or regulatory penalties than the unit liquid cost.

### 5.3 Implementation Cost, Assumptions & Next Steps
- **Low Software Footprint:** The twin requires only the existing PLC valve-open command and inline fill sensor (`twin_prediction = flow × time`), running with $O(1)$ per-bottle state and zero external ML training overhead.
- **Scope & Assumptions:** Results reflect the project's single-fault, linear-drift, zero-mean Gaussian noise (`SD = 1 mL`) assumptions and assume each 2-minute recalibration restores nominal `250 mL/s` flow.
- **Recommended Next Steps:**
  1. **Shadow-mode plant pilot:** Connect `live_station.py` / the residual detector to live PLC tags in read-only mode to validate sensor noise distribution against the `1 mL` SD model assumption.
  2. **Adaptive thresholds:** Extend `twin_prediction()` for multi-SKU bottle volumes (`VALVE_OPEN_S` variants) and multi-head nozzle indexing.
  3. **Operator training:** Deploy the interactive WebGL/Unity `StationView` simulator and `outputs/dashboard.html` replay to train line operators on early drift response.
