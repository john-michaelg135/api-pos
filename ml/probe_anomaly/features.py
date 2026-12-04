"""
Order features for the Probe anomaly models (issue #49).

Extracted from ms-pos-probe ai-service/app/services/anomaly_engine.py so POS trains from its own code.
The C# detector (Applications/Probe/Anomaly/ProbeAnomalyEngine.cs) computes the same features when it
scores an order; keep the two in step. All times are Philippine time (Asia/Manila).
"""

from __future__ import annotations

import re
from datetime import datetime

import numpy as np
import pandas as pd

SEGMENTS = ("Store", "Bazaar", "Institutional", "Online")
SEGMENT_LABEL = {
    "Store": "walk-in store",
    "Bazaar": "bazaar",
    "Institutional": "institutional",
    "Online": "online",
}
MODEL_FEATURES = ["log_total", "log_units", "log_unit_price", "has_discount", "hour_sin", "hour_cos"]
Z_MEDIUM = 3.5
MAD_FLOOR = 0.05

_WEIGHT_RE = re.compile(r"(?P<value>\d+(?:[.,]\d+)?)\s*(?P<unit>kg|g)\b", re.IGNORECASE)


def segment_of(order_type: str | None, order_source: str | None) -> str:
    """The sales channel an order is judged against."""
    if (order_source or "").lower() == "ecommerce" or (order_type or "").lower() == "online":
        return "Online"
    if (order_type or "").lower() == "institutional":
        return "Institutional"
    if (order_type or "").lower() == "bazaar":
        return "Bazaar"
    return "Store"


def parse_weight_kg(variation_name: str | None) -> float | None:
    match = _WEIGHT_RE.search(variation_name or "")
    if not match:
        return None
    value = float(match.group("value").replace(",", "."))
    if value <= 0:
        return None
    return value if match.group("unit").lower() == "kg" else value / 1000.0


def order_weight_kg(items) -> float | None:
    if not items:
        return None
    total = 0.0
    for item in items:
        kg = parse_weight_kg(item.get("name"))
        if kg is None:
            return None
        total += kg * float(item.get("qty") or 0)
    return total


def robust_stats(values: pd.Series) -> dict:
    median = float(values.median())
    mad = float((values - median).abs().median())
    return {"median": median, "mad": max(mad, MAD_FLOOR), "n": int(len(values))}


def robust_z(value: float, stats: dict) -> float:
    return 0.6745 * (value - stats["median"]) / stats["mad"]


def add_model_columns(df: pd.DataFrame) -> pd.DataFrame:
    """Feature columns shared by training and scoring."""
    out = df.copy()
    total = out["total_amount"].astype(float).clip(lower=0)
    units = out["units"].astype(float).clip(lower=0)
    out["log_total"] = np.log1p(total)
    out["log_units"] = np.log1p(units)
    out["log_unit_price"] = np.log1p(np.where(units > 0, total / units.where(units > 0, 1), 0.0))
    out["has_discount"] = out["has_discount"].astype(float)
    hour = out["hour"].astype(float)
    out["hour_sin"] = np.sin(2 * np.pi * hour / 24)
    out["hour_cos"] = np.cos(2 * np.pi * hour / 24)
    return out


def prepare_orders(df: pd.DataFrame) -> pd.DataFrame:
    """Normalise order rows: channel, local hour/date, weight, numeric types."""
    if df.empty:
        return df.assign(segment=[], hour=[], local_date=[], weight_kg=[])
    out = df.copy()
    out["segment"] = [segment_of(t, s) for t, s in zip(out["order_type"], out["order_source"])]
    local = pd.to_datetime(out["created_local"])
    out["hour"] = local.dt.hour
    out["local_date"] = local.dt.date
    out["total_amount"] = out["total_amount"].astype(float)
    out["paid_amount"] = out["paid_amount"].astype(float)
    out["units"] = out["units"].astype(float)
    out["has_discount"] = out["has_discount"].astype(bool)
    out["weight_kg"] = [order_weight_kg(items) for items in out["items"]]
    return add_model_columns(out)


# The same rows the C# scanner reads, from the POS database.
ORDERS_SQL = """
    SELECT
        o."OrderId"                             AS order_id,
        o."OrderNumber"                         AS order_number,
        o."OrderType"                           AS order_type,
        o."OrderSource"                         AS order_source,
        o."LocationId"                          AS location_id,
        l."LocationName"                        AS location_name,
        o."SubmittedBy"::TEXT                   AS cashier_id,
        (o."CreatedAt" AT TIME ZONE 'Asia/Manila') AS created_local,
        o."TotalAmount"::FLOAT                  AS total_amount,
        o."PaymentMethod"                       AS payment_method,
        o."PaymentStatus"                       AS payment_status,
        o."OrderStatus"                         AS order_status,
        (o."SeniorPwdId" IS NOT NULL AND o."SeniorPwdId" <> '') AS has_discount,
        COALESCE(i.units, 0)                    AS units,
        COALESCE(i.items, '[]'::json)           AS items,
        COALESCE(p.paid, 0)::FLOAT              AS paid_amount
    FROM "Orders" o
    LEFT JOIN "Locations" l ON l."LocationId" = o."LocationId"
    LEFT JOIN LATERAL (
        SELECT SUM(oi."Quantity") AS units,
               json_agg(json_build_object('name', pv."VariationName", 'qty', oi."Quantity")) AS items
        FROM "OrderItems" oi
        JOIN "ProductVariations" pv ON pv."VariationId" = oi."VariationId"
        WHERE oi."OrderId" = o."OrderId"
    ) i ON TRUE
    LEFT JOIN LATERAL (
        SELECT SUM(pay."AmountPaid") AS paid
        FROM "Payments" pay
        WHERE pay."OrderId" = o."OrderId" AND pay."PaymentStatus" IN ('Success', 'Paid')
    ) p ON TRUE
    WHERE o."CreatedAt" >= %(since)s AND o."CreatedAt" < %(until)s
      AND o."OrderStatus" NOT IN ('Cancelled', 'Rejected', 'Voided')
    ORDER BY o."CreatedAt"
"""


def fetch_order_history(conn, since: datetime, until: datetime) -> pd.DataFrame:
    """Sales (not cancelled, rejected or voided) created in [since, until), UTC."""
    cursor = conn.cursor()
    try:
        cursor.execute(ORDERS_SQL, {"since": since, "until": until})
        columns = [d[0] for d in cursor.description]
        return prepare_orders(pd.DataFrame(cursor.fetchall(), columns=columns))
    finally:
        cursor.close()


def orders_from_json(rows: list[dict]) -> pd.DataFrame:
    """Order history from a JSON export (one object per order, the columns ORDERS_SQL returns)."""
    df = pd.DataFrame(rows)
    if df.empty:
        return prepare_orders(df)
    for column, default in (("paid_amount", 0.0), ("items", None), ("order_status", "Completed"),
                            ("payment_status", "Paid"), ("location_name", None)):
        if column not in df:
            df[column] = default
    df["items"] = [items if isinstance(items, list) else [] for items in df["items"]]
    return prepare_orders(df)
