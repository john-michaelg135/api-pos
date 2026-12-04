"""
Migration check only (issue #49): runs the ms-pos-probe engine on the fixture scenarios and stores what it raised,
so the POS tests compare against the source without needing it afterwards.

What it does:
1. Exports the model scenario's history in the trainer's JSON format and trains with the POS trainer
   (iforest_fixture.json for POS, iforest_fixture.pkl for the source engine; same fit).
2. Scores the held-out orders with the source engine's score_with_models and the pickle, and with the POS export,
   and checks they agree.
3. Runs the source scan_history on both scenarios. Its PostgreSQL reads are answered from the scenario records,
   and alerts go to an in-memory DuckDB, as in the standalone service.
4. Writes rules-expected.json and model-expected.json next to the scenarios.

Usage (from api-pos, with the ms-pos-probe venv, which has duckdb and structlog):
    <ms-pos-probe>/ai-service/venv/Scripts/python -m ml.probe_anomaly.reference.capture_reference --source <ms-pos-probe>/ai-service
"""

from __future__ import annotations

import argparse
import json
import pickle
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path

import numpy as np
import pandas as pd

from .. import train_iforest
from ..export import decision_from_json
from ..features import MODEL_FEATURES, prepare_orders

API_ROOT = Path(__file__).resolve().parents[3]
FIXTURES = API_ROOT / "tests" / "ApiPos.Tests" / "Fixtures" / "ProbeAnomaly"
UTC = timezone.utc
MANILA = timedelta(hours=8)
ARTIFACT_ID = "iforest_fixture"


def parse(t: str) -> datetime:
    return datetime.fromisoformat(t.replace("Z", "+00:00"))


def local(t: datetime) -> datetime:
    return (t.astimezone(UTC) + MANILA).replace(tzinfo=None)


class Records:
    """The scenario as the source engine's SQL would return it."""

    def __init__(self, scenario: dict):
        self.s = scenario
        self.locations = {l["id"]: l["name"] for l in scenario["locations"]}
        self.variations = {v["id"]: v["name"] for v in scenario["variations"]}
        self.orders = {o["id"]: o for o in scenario["orders"]}

    def order_rows(self) -> list[dict]:
        rows = []
        for o in sorted(self.s["orders"], key=lambda o: (o["created_utc"], o["id"])):
            items = [{"name": self.variations[i["variation_id"]], "qty": i["qty"]} for i in o["items"]]
            rows.append({
                "order_id": o["id"], "order_number": o["number"], "order_type": o["type"], "order_source": o["source"],
                "location_id": o["location_id"], "location_name": self.locations.get(o["location_id"]),
                "cashier_id": None if o["submitted_by"] is None else str(o["submitted_by"]),
                "created_local": local(parse(o["created_utc"])), "total_amount": float(o["total"]),
                "payment_method": "Cash", "payment_status": o["payment_status"], "order_status": o["order_status"],
                "has_discount": bool(o["senior_id"]), "units": sum(i["qty"] for i in o["items"]),
                "items": items if items else [], "paid_amount": float(sum(p["amount"] for p in o["payments"] if p["status"] in ("Success", "Paid"))),
                "_created": parse(o["created_utc"]), "_updated": parse(o["updated_utc"]),
            })
        return rows

    def refund_rows(self) -> list[dict]:
        rows = []
        for r in sorted(self.s["refunds"], key=lambda r: (r["created_utc"], r["id"])):
            o = self.orders[r["order_id"]]
            line = next((i for i in o["items"] if i["variation_id"] == r["variation_id"]), None)
            rows.append({
                "refund_id": r["id"], "order_id": o["id"], "order_number": o["number"], "order_type": o["type"],
                "order_source": o["source"], "location_id": r["location_id"], "location_name": self.locations.get(r["location_id"]),
                "status": r["status"], "requested_by": str(r["requested_by"]),
                "approved_by": None if r["approved_by"] is None else str(r["approved_by"]),
                "created_local": local(parse(r["created_utc"])),
                "refund_amount": float(line["unit_price"] * r["qty"]) if line else 0.0,
                "_created": parse(r["created_utc"]), "_updated": parse(r["updated_utc"]),
            })
        return rows

    def void_rows(self, since: datetime) -> list[dict]:
        rows = []
        for o in sorted(self.s["orders"], key=lambda o: (o["updated_utc"], o["id"])):
            updated = parse(o["updated_utc"])
            if o["order_status"] != "Voided" or updated < since:
                continue
            requests = sorted((h for h in o["history"] if h["new_status"] == "Void Requested"), key=lambda h: h["created_utc"])
            person = requests[-1]["changed_by"] if requests else o["submitted_by"]
            rows.append({
                "order_id": o["id"], "order_number": o["number"], "person_id": None if person is None else str(person),
                "location_id": o["location_id"], "location_name": self.locations.get(o["location_id"]),
                "amount": float(o["total"]), "local_date": local(updated).date(),
            })
        return rows

    def void_request_rows(self, since: datetime) -> list[dict]:
        rows = []
        for o in self.s["orders"]:
            for h in o["history"]:
                if h["new_status"] != "Void Requested" or h["changed_by"] is None or o["location_id"] is None:
                    continue
                if parse(h["created_utc"]) < since:
                    continue
                rows.append({
                    "person_id": str(h["changed_by"]), "location_id": o["location_id"], "order_id": o["id"],
                    "amount": float(o["total"]), "order_number": o["number"], "location_name": self.locations.get(o["location_id"]),
                    "created_local": local(parse(h["created_utc"])),
                })
        return rows


def frame(rows: list[dict], drop=("_created", "_updated")) -> pd.DataFrame:
    df = pd.DataFrame(rows)
    return df.drop(columns=[c for c in drop if c in df.columns])


def install_fake_database(ae, records: Records):
    """Answers the source engine's SQL from the scenario."""

    def query(_cursor, sql: str, params: dict) -> pd.DataFrame:
        since, until = params.get("since"), params.get("until")
        if until in (None, "infinity"):
            until = datetime.max.replace(tzinfo=UTC)

        def window(rows, key):
            return [r for r in rows if r[key] >= since and (("%(until)s" not in sql) or r[key] < until)]

        if "json_agg" in sql:
            key = "_updated" if '"UpdatedAt" > %(since)s' in sql else "_created"
            rows = [r for r in records.order_rows() if (r[key] > since if key == "_updated" else r[key] >= since)]
            if "%(until)s" in sql:
                rows = [r for r in rows if r["_created"] < until]
            return frame(rows)
        if "refund_amount" in sql and '"RefundRequests" rr' in sql:
            key = "_updated" if 'rr."UpdatedAt" > %(since)s' in sql else "_created"
            return frame(window(records.refund_rows(), key))
        if 'o."OrderStatus" = \'Voided\'' in sql:
            return frame(records.void_rows(since))
        if '"OrderStatusHistories" h' in sql and "created_local" in sql:
            return frame(records.void_request_rows(since))
        raise AssertionError("Unexpected query: " + sql[:200])

    class Cursor:
        def __init__(self):
            self.rows = []

        def execute(self, sql, params=None):
            if "PosStaffUsers" in sql:
                self.rows = [(s["id"], s["name"]) for s in records.s["staff"]]

        def fetchall(self):
            return self.rows

        def close(self):
            pass

    class Connection:
        def cursor(self):
            return Cursor()

        def rollback(self):
            pass

    ae._query = query
    return Connection()


def run_source_history(ae, init_schema, scenario: dict, models) -> list[dict]:
    import duckdb

    records = Records(scenario)
    pg = install_fake_database(ae, records)
    ae.load_models = lambda: models
    duck = duckdb.connect(":memory:")
    init_schema(duck)
    until = parse(scenario["until_utc"])
    ae.scan_history(pg, duck, until, days=scenario["days"])
    rows = duck.execute("""
        SELECT dedup_key, alert_kind, risk_level, reason, order_id, transaction_amount, anomaly_score, cashier_id,
               cashier_name, location_id, location_name, detected_at, order_type, details
        FROM anomaly_alerts ORDER BY dedup_key
    """).fetchall()
    columns = ["dedup_key", "kind", "risk", "reason", "order_number", "amount", "score", "cashier_id", "cashier_name",
               "location_id", "location_name", "occurred_at", "segment", "details"]
    out = []
    for row in rows:
        alert = dict(zip(columns, row))
        alert["amount"] = float(alert["amount"])
        alert["occurred_at"] = alert["occurred_at"].replace(tzinfo=UTC).strftime("%Y-%m-%dT%H:%M:%SZ")
        alert["details"] = json.loads(alert["details"]) if alert["details"] else None
        out.append(alert)
    return out


def training_rows(scenario: dict) -> list[dict]:
    trained_until = parse(scenario["trained_until_utc"])
    rows = [r for r in Records(scenario).order_rows() if r["_created"] < trained_until]
    for r in rows:
        r["created_local"] = r["created_local"].isoformat()
        r.pop("_created"), r.pop("_updated")
    return rows


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True, help="ms-pos-probe/ai-service directory")
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    sys.path.insert(0, str(Path(args.source).resolve()))
    from app.services import anomaly_engine as ae  # noqa: E402  (source engine, migration check only)
    from app.schemas.database import init_schema  # noqa: E402

    rules = json.loads((FIXTURES / "rules-scenario.json").read_text(encoding="utf-8"))
    model_scenario = json.loads((FIXTURES / "model-scenario.json").read_text(encoding="utf-8"))

    # 1. Train with the POS trainer on the scenario's history.
    history_file = FIXTURES / "model-training-orders.json"
    history_file.write_text(json.dumps(training_rows(model_scenario), indent=0), encoding="utf-8")
    code = train_iforest.main(["--orders-json", str(history_file), "--as-of", model_scenario["trained_until_utc"],
                               "--out-dir", str(FIXTURES), "--artifact-id", ARTIFACT_ID, "--pickle"])
    if code != 0:
        raise SystemExit(f"Training failed with exit code {code}")
    artifact = json.loads((FIXTURES / f"{ARTIFACT_ID}.json").read_text(encoding="utf-8"))
    with open(FIXTURES / f"{ARTIFACT_ID}.pkl", "rb") as f:
        models = pickle.load(f)

    # 2. Held-out orders: the source engine's own scoring of each order with its channel model.
    rows = Records(model_scenario).order_rows()
    by_id = {r["order_id"]: r for r in rows}
    held = []
    for label, order_id in model_scenario["held_out"].items():
        df = ae.prepare_orders(frame([by_id[order_id]]))
        expected = ae.score_with_models(df, models)
        score, risk = expected.get(df.index[0], (0.0, None))
        segment = df.iloc[0]["segment"]
        features = df[MODEL_FEATURES].values.astype(float)
        pos_score = float(decision_from_json(artifact["segments"][segment], features)[0])
        if abs(pos_score - score) > train_iforest.SCORE_TOLERANCE:
            raise SystemExit(f"{label}: POS export {pos_score} differs from the source engine {score}")
        other = next(s for s in artifact["segments"] if s != segment)
        held.append({
            "label": label, "order_id": order_id, "segment": segment, "features": features[0].tolist(),
            "score": score, "risk": risk,
            "other_channel": other,
            "other_channel_score": float(decision_from_json(artifact["segments"][other], features)[0]),
        })
        print(f"{label:18} {segment:7} score {score:+.6f} risk {risk}")

    # 3. The source engine's history replay on each scenario.
    rule_alerts = run_source_history(ae, init_schema, rules, None)
    model_alerts = run_source_history(ae, init_schema, model_scenario, models)

    (FIXTURES / "rules-expected.json").write_text(json.dumps({"alerts": rule_alerts}, indent=1, ensure_ascii=False), encoding="utf-8")
    (FIXTURES / "model-expected.json").write_text(json.dumps({
        "artifact_id": ARTIFACT_ID,
        "tolerance": train_iforest.SCORE_TOLERANCE,
        "held_out": held,
        "alerts": model_alerts,
    }, indent=1, ensure_ascii=False), encoding="utf-8")
    (FIXTURES / f"{ARTIFACT_ID}.pkl").unlink()   # the POS tests need only the JSON artifact
    print(f"rules: {len(rule_alerts)} alerts; model: {len(model_alerts)} alerts")
    for a in rule_alerts:
        print(f"  {a['kind']:15} {a['risk']:6} {a['reason'][:110]}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
