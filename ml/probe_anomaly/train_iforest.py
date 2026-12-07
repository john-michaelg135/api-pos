"""
Probe anomaly models (issue #49): one Isolation Forest per sales channel, trained from POS order history.

Extracted from ms-pos-probe ai-service/scripts/train_iforest.py. POS owns this entry point; nothing here
needs ms-pos-probe or its services.

Walk-in, bazaar, institutional and online orders have very different sizes, so each channel with at least
40 orders in the training window gets its own model, on the same features the detector uses:

    log(total), log(units), log(price per unit), Senior/PWD discount, hour of day (cyclical)

Output: a version 2 artifact, iforest_<UTC stamp>.json, in the model directory the API loads from
(PROBE_ANOMALY_MODEL_DIR, default api-pos/probe-models). It holds each channel's fitted forest, fitted
scaler, High-risk threshold and the shared feature order. Before saving, every training order is scored
again from the JSON and compared with scikit-learn; a mismatch stops the run.

Evaluation: there are no confirmed fraud labels, so each model is checked against proxy labels (an order
far outside its channel's usual amount, units or price per unit). Precision, recall and F1 are a sanity
check, not a measured fraud rate.

Usage (from api-pos):
    python -m ml.probe_anomaly.train_iforest                      # reads DATABASE_URL (or POSTGRES_* vars)
    python -m ml.probe_anomaly.train_iforest --orders-json history.json --as-of 2026-12-01T00:00:00Z
Options: --contamination 0.01  --out-dir DIR  --pickle (also write a scikit-learn .pkl for migration checks)
         --summary-json FILE (counts and outcome for the scheduled run's summary; never order records)
Exit code 3: no channel had enough orders, nothing saved.
"""

from __future__ import annotations

import argparse
import json
import os
import pickle
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path

import numpy as np
import pandas as pd
from sklearn.ensemble import IsolationForest
from sklearn.metrics import classification_report, confusion_matrix
from sklearn.preprocessing import StandardScaler

from .export import decision_from_json, forest_to_json
from .features import (
    MODEL_FEATURES, SEGMENT_LABEL, SEGMENTS, Z_MEDIUM, fetch_order_history, orders_from_json, robust_stats, robust_z,
)

ARTIFACT_VERSION = 2
TRAINING_DAYS = 180
MIN_TRAINING_ORDERS = 40
N_ESTIMATORS = 200
RANDOM_STATE = 42
# Exported scores must equal scikit-learn's to this many decimal places (see PROBE-ANOMALY-ALERTS.md).
SCORE_TOLERANCE = 1e-9

API_ROOT = Path(__file__).resolve().parents[2]


def default_model_dir() -> Path:
    configured = os.environ.get("PROBE_ANOMALY_MODEL_DIR")
    return Path(configured) if configured else API_ROOT / "probe-models"


def database_dsn() -> str:
    """DATABASE_URL, or the split POSTGRES_* variables the API also accepts."""
    url = os.environ.get("DATABASE_URL")
    if url:
        return url
    host = os.environ.get("POSTGRES_DB_HOST", "localhost")
    port = os.environ.get("POSTGRES_DB_PORT", "5432")
    user = os.environ.get("POSTGRES_USERNAME", "postgres")
    password = os.environ.get("POSTGRES_PASSWORD", "")
    name = os.environ.get("POSTGRES_DB", "pos_db")
    return f"host={host} port={port} dbname={name} user={user} password={password}"


def proxy_labels(group: pd.DataFrame) -> np.ndarray:
    labels = np.zeros(len(group), dtype=int)
    for column in ("log_total", "log_units", "log_unit_price"):
        stats = robust_stats(group[column])
        z = group[column].apply(lambda v: abs(robust_z(v, stats)))
        labels |= (z >= Z_MEDIUM).to_numpy().astype(int)
    return labels


def load_orders(args, as_of: datetime) -> pd.DataFrame:
    since = as_of - timedelta(days=TRAINING_DAYS)
    if args.orders_json:
        rows = json.loads(Path(args.orders_json).read_text(encoding="utf-8"))
        orders = orders_from_json(rows.get("orders", rows) if isinstance(rows, dict) else rows)
        if orders.empty:
            return orders
        # The same window and statuses as the database read.
        created_utc = pd.to_datetime(orders["created_local"]) - pd.Timedelta(hours=8)
        keep = ((created_utc >= since.replace(tzinfo=None)) & (created_utc < as_of.replace(tzinfo=None))
                & ~orders["order_status"].isin(["Cancelled", "Rejected", "Voided"]))
        return orders[keep].reset_index(drop=True)

    import psycopg2  # only needed when reading the database

    conn = psycopg2.connect(database_dsn())
    conn.set_session(readonly=True)
    try:
        return fetch_order_history(conn, since, as_of)
    finally:
        conn.close()


def channel_counts(orders: pd.DataFrame) -> dict[str, int]:
    """Eligible orders per channel in the window, every channel listed."""
    if orders.empty:
        return {seg: 0 for seg in SEGMENTS}
    return {seg: int((orders["segment"] == seg).sum()) for seg in SEGMENTS}


def write_summary(path: str | None, summary: dict) -> None:
    """Counts and outcome only, for .github/workflows/probe-model-training.yml. No order records, no connection details."""
    if not path:
        return
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(summary, indent=2), encoding="utf-8")


def train(orders: pd.DataFrame, contamination: float):
    segments, exported = {}, {}
    all_true, all_pred = [], []
    for seg in SEGMENTS if not orders.empty else ():
        group = orders[orders["segment"] == seg].reset_index(drop=True)
        print(f"\n-- {SEGMENT_LABEL[seg]} ({len(group):,} orders) --")
        if len(group) < MIN_TRAINING_ORDERS:
            print(f"  Skipped: needs at least {MIN_TRAINING_ORDERS} orders. Rules and statistics still cover this channel.")
            continue

        scaler = StandardScaler()
        X_raw = group[MODEL_FEATURES].values
        X = scaler.fit_transform(X_raw)
        model = IsolationForest(n_estimators=N_ESTIMATORS, contamination=contamination, random_state=RANDOM_STATE, n_jobs=-1)
        model.fit(X)
        scores = model.decision_function(X)
        predicted = (scores < 0).astype(int)
        threshold_high = float(np.quantile(scores, contamination / 5))

        entry = forest_to_json(model, scaler)
        replay = decision_from_json(entry, X_raw)
        drift = float(np.max(np.abs(replay - scores)))
        if drift > SCORE_TOLERANCE:
            raise SystemExit(f"Exported {seg} model scores differ from scikit-learn by {drift:.3g}; nothing saved.")
        print(f"  Export check: {len(group):,} scores match scikit-learn (largest difference {drift:.3g})")

        segments[seg] = {"model": model, "scaler": scaler, "n": int(len(group)), "threshold_high": threshold_high}
        exported[seg] = {"n": int(len(group)), "threshold_high": threshold_high, **entry}
        labels = proxy_labels(group)
        all_true.extend(labels.tolist())
        all_pred.extend(predicted.tolist())
        print(f"  Flagged {predicted.sum():,} orders; {labels.sum():,} are outside the usual range")
    return segments, exported, all_true, all_pred


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Train Probe's per-channel Isolation Forest models from POS order history.")
    parser.add_argument("contamination_pos", nargs="?", type=float, help=argparse.SUPPRESS)
    parser.add_argument("--contamination", type=float, default=0.01)
    parser.add_argument("--orders-json", help="Order history exported as JSON instead of reading the database.")
    parser.add_argument("--as-of", help="End of the training window (ISO time, UTC). Default: now.")
    parser.add_argument("--out-dir", help="Model directory. Default: PROBE_ANOMALY_MODEL_DIR or api-pos/probe-models.")
    parser.add_argument("--artifact-id", help="Name of the artifact. Default: iforest_<UTC stamp>.")
    parser.add_argument("--pickle", action="store_true", help="Also write the scikit-learn objects (.pkl) for migration checks.")
    parser.add_argument("--summary-json", help="Also write the run's counts and outcome (no order records) to this file.")
    args = parser.parse_args(argv)
    sys.stdout.reconfigure(encoding="utf-8")

    contamination = args.contamination_pos if args.contamination_pos is not None else args.contamination
    as_of = (datetime.fromisoformat(args.as_of.replace("Z", "+00:00")) if args.as_of else datetime.now(timezone.utc)).astimezone(timezone.utc)
    out_dir = Path(args.out_dir) if args.out_dir else default_model_dir()

    print("Probe anomaly model training (per channel)")
    print(f"Contamination: {contamination}  Window: {TRAINING_DAYS} days to {as_of.isoformat()}")
    orders = load_orders(args, as_of)
    print(f"Loaded {len(orders):,} orders")

    counts = channel_counts(orders)
    summary = {
        "outcome": "skipped",
        "window_start": (as_of - timedelta(days=TRAINING_DAYS)).isoformat(),
        "window_end": as_of.isoformat(),
        "training_days": TRAINING_DAYS,
        "min_training_orders": MIN_TRAINING_ORDERS,
        "contamination": contamination,
        "orders_loaded": int(len(orders)),
        "channels": [
            {"segment": seg, "label": SEGMENT_LABEL[seg], "orders": counts[seg], "trained": False}
            for seg in SEGMENTS
        ],
        "artifact_id": None,
        "artifact_file": None,
        "metrics": None,
    }

    segments, exported, all_true, all_pred = train(orders, contamination)
    if not segments:
        print("\nNo channel had enough orders to train a model. Nothing saved.")
        write_summary(args.summary_json, summary)
        return 3

    cm = confusion_matrix(all_true, all_pred, labels=[0, 1])
    report = classification_report(all_true, all_pred, labels=[0, 1], target_names=["Normal", "Anomaly"], output_dict=True, zero_division=0)
    metrics = {
        "precision": report["Anomaly"]["precision"],
        "recall": report["Anomaly"]["recall"],
        "f1_score": report["Anomaly"]["f1-score"],
        "confusion_matrix": cm.tolist(),
        "label_source": "proxy: robust z-score >= 3.5 on amount, units or price per unit within the channel",
    }
    print(f"\nAgreement with proxy labels: precision {metrics['precision']:.4f}, recall {metrics['recall']:.4f}, F1 {metrics['f1_score']:.4f}")

    artifact_id = args.artifact_id or f"iforest_{datetime.now(timezone.utc).strftime('%Y%m%d_%H%M%S')}"
    trained_at = datetime.now(timezone.utc).isoformat()
    common = {
        "version": ARTIFACT_VERSION,
        "artifact_id": artifact_id,
        "feature_names": MODEL_FEATURES,
        "contamination": contamination,
        "training_days": TRAINING_DAYS,
        "trained_until": as_of.isoformat(),
        "metrics": metrics,
        "trained_at": trained_at,
    }
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{artifact_id}.json"
    pending = path.with_suffix(".tmp")
    pending.write_text(json.dumps({**common, "segments": exported}), encoding="utf-8")
    pending.replace(path)
    print(f"\nArtifact {artifact_id} saved to {path}")
    print(f"Channels: {', '.join(sorted(exported))}")

    summary.update({
        "outcome": "trained",
        "artifact_id": artifact_id,
        "artifact_file": path.name,
        "metrics": {k: metrics[k] for k in ("precision", "recall", "f1_score")},
    })
    for channel in summary["channels"]:
        channel["trained"] = channel["segment"] in exported
    write_summary(args.summary_json, summary)

    if args.pickle:
        pkl = out_dir / f"{artifact_id}.pkl"
        with open(pkl, "wb") as f:
            pickle.dump({**common, "segments": segments}, f)
        print(f"scikit-learn copy (migration checks only): {pkl}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
