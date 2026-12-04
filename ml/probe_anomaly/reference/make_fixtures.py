"""
Reproducible POS records for the Probe anomaly tests (issue #49). Same seed, same records.

Writes two scenarios to tests/ApiPos.Tests/Fixtures/ProbeAnomaly/:

- rules-scenario.json: two branches of ordinary walk-in sales plus one of each alert the checks raise (a flagged
  sale, a cashier's Senior/PWD discount pattern, a self-approved and an oversized refund, a refund burst, a void
  burst, a high cashier void rate) and controls (ordinary sales, an institutional order and a branch with too
  little history for their own baselines).
- model-scenario.json: 180 days of walk-in and online orders (enough to train both channels) and held-out orders
  after the training window: ordinary ones and ones the trained model flags.

Records are what the POS database holds (orders, items, payments, status history, refund requests), so the C#
tests and the reference capture read the same rows.

Usage (from api-pos): python -m ml.probe_anomaly.reference.make_fixtures
"""

from __future__ import annotations

import json
import random
from datetime import datetime, timedelta, timezone
from pathlib import Path

API_ROOT = Path(__file__).resolve().parents[3]
OUT_DIR = API_ROOT / "tests" / "ApiPos.Tests" / "Fixtures" / "ProbeAnomaly"
UTC = timezone.utc

ANTIPOLO, CAINTA = 1, 2
JAR, TUB, POUCH = 11, 12, 13
VARIATIONS = [
    {"id": JAR, "product": "Ube Jam", "name": "UJM-SM-250|Jar|250g", "price": 180.0},
    {"id": TUB, "product": "Ube Jam", "name": "UJM-TB-500|Tub|500g", "price": 320.0},
    {"id": POUCH, "product": "Ube Halaya Tidbit", "name": "UHT-PO-99|Pouch|99g", "price": 95.0},
]
PRICE = {v["id"]: v["price"] for v in VARIATIONS}
STAFF = [
    {"id": 1001, "name": "Ana Cruz"}, {"id": 1002, "name": "Ben Reyes"}, {"id": 1003, "name": "Carla Santos"},
    {"id": 1004, "name": "Dino Garcia"}, {"id": 1005, "name": "Ella Mendoza"},
]


def iso(t: datetime) -> str:
    return t.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%SZ")


def manila(day: datetime, hour: int, minute: int = 0) -> datetime:
    """A Manila wall-clock time on `day` (a Manila date at midnight, naive) as UTC."""
    return (day + timedelta(hours=hour, minutes=minute) - timedelta(hours=8)).replace(tzinfo=UTC)


class Builder:
    def __init__(self, seed: int):
        self.rng = random.Random(seed)
        self.orders: list[dict] = []
        self.refunds: list[dict] = []
        self._order_id = 5000
        self._refund_id = 700

    def order(self, *, location: int, cashier: int | None, at: datetime, lines: list[tuple[int, int]],
              order_type: str = "Store", source: str = "POS", status: str = "Completed", payment_status: str = "Paid",
              paid: float | None = None, senior: bool = False, price: dict | None = None, updated: datetime | None = None,
              history: list[dict] | None = None) -> dict:
        self._order_id += 1
        prices = price or {}
        items = [{"variation_id": v, "qty": q, "unit_price": prices.get(v, PRICE[v])} for v, q in lines]
        total = round(sum(i["qty"] * i["unit_price"] for i in items) * (0.8 if senior else 1.0), 2)
        amount = total if paid is None else paid
        order = {
            "id": self._order_id,
            "number": f"ORD-{at.astimezone(UTC):%Y%m%d}-{self._order_id}",
            "type": order_type,
            "source": source,
            "location_id": location,
            "submitted_by": cashier,
            "created_utc": iso(at),
            "updated_utc": iso(updated or at),
            "total": total,
            "payment_status": payment_status,
            "order_status": status,
            "senior_id": f"SC-{self._order_id}" if senior else None,
            "items": items,
            "payments": [{"amount": amount, "status": "Success"}] if amount > 0 else [],
            "history": history or [],
        }
        self.orders.append(order)
        return order

    def refund(self, *, order: dict, qty: int, requested_by: int, at: datetime, status: str = "Pending",
               approved_by: int | None = None) -> dict:
        self._refund_id += 1
        item = order["items"][0]
        refund = {
            "id": self._refund_id,
            "order_id": order["id"],
            "variation_id": item["variation_id"],
            "location_id": order["location_id"],
            "qty": qty,
            "amount": round(qty * item["unit_price"], 2),
            "status": status,
            "requested_by": requested_by,
            "approved_by": approved_by,
            "created_utc": iso(at),
            "updated_utc": iso(at + timedelta(minutes=30)),
        }
        self.refunds.append(refund)
        return refund

    def counter_sale(self, location: int, cashier: int, day: datetime, senior: bool = False) -> dict:
        hour = self.rng.choice([9, 10, 10, 11, 12, 12, 13, 14, 15, 16, 17, 18])
        variation = self.rng.choice([JAR, JAR, JAR, TUB, POUCH])
        qty = self.rng.choice([1, 1, 1, 2, 2])
        return self.order(location=location, cashier=cashier, at=manila(day, hour, self.rng.randrange(60)),
                          lines=[(variation, qty)], senior=senior)


def base(until: datetime, days: int) -> dict:
    return {
        "until_utc": iso(until),
        "days": days,
        "locations": [{"id": ANTIPOLO, "name": "Antipolo Store Branch"}, {"id": CAINTA, "name": "Cainta Store Branch"}],
        "staff": STAFF,
        "variations": [{k: v for k, v in var.items() if k != "price"} for var in VARIATIONS],
    }


def rules_scenario() -> dict:
    # Sunday 29 Nov 2026, 11 pm Manila; the replay covers the 45 days before it.
    until = datetime(2026, 11, 29, 15, 0, tzinfo=UTC)
    days = 45
    b = Builder(seed=49)
    first = datetime(2026, 11, 29) - timedelta(days=days + 120)   # Manila dates, naive

    day = first
    while day <= datetime(2026, 11, 29):
        recent = day >= datetime(2026, 11, 29) - timedelta(days=30)
        for _ in range(b.rng.randint(5, 8)):
            cashier = b.rng.choice([1001, 1001, 1002, 1002, 1003])
            # Carla grants Senior/PWD discounts on most of her sales in the last month; the branch rarely does.
            senior = (cashier == 1003 and recent and b.rng.random() < 0.6) or b.rng.random() < 0.02
            b.counter_sale(ANTIPOLO, cashier, day, senior=senior)
        if recent and b.rng.random() < 0.7:
            b.counter_sale(ANTIPOLO, 1004, day)
        if day.weekday() == 5 and b.rng.random() < 0.5:   # a few Saturday sales at Cainta: too few for its own baseline
            b.counter_sale(CAINTA, 1005, day)
        if day.day in (3, 17):                             # online orders, delivered from Antipolo
            b.order(location=ANTIPOLO, cashier=0, at=manila(day, 20), lines=[(JAR, 2)], order_type="Online", source="Ecommerce")
        day += timedelta(days=1)

    d = lambda month, dd: datetime(2026, month, dd)       # noqa: E731

    # A flagged sale: 40 jars rung up as a walk-in sale.
    big = b.order(location=ANTIPOLO, cashier=1002, at=manila(d(11, 20), 15, 12), lines=[(JAR, 40)])
    # A walk-in sale at 3 am.
    b.order(location=ANTIPOLO, cashier=1001, at=manila(d(11, 21), 3, 5), lines=[(JAR, 1)])
    # Marked Paid with no payment recorded.
    b.order(location=ANTIPOLO, cashier=1001, at=manila(d(11, 22), 11, 40), lines=[(TUB, 2)], paid=0.0)
    # Institutional order under the 20 kg minimum; institutional history is too thin for an amount baseline.
    b.order(location=ANTIPOLO, cashier=1002, at=manila(d(11, 23), 10, 0), lines=[(JAR, 12)], order_type="Institutional")
    # A large sale at Cainta: judged against all branches, since Cainta has too little history of its own.
    b.order(location=CAINTA, cashier=1005, at=manila(d(11, 24), 14, 0), lines=[(TUB, 25)])
    # Refunds: one self-approved, one for most of the 40-jar sale.
    some = b.counter_sale(ANTIPOLO, 1001, d(11, 18))
    b.refund(order=some, qty=1, requested_by=1002, approved_by=1002, status="Approved", at=manila(d(11, 18), 18, 0))
    b.refund(order=big, qty=30, requested_by=1001, at=manila(d(11, 25), 16, 0))
    # Refund burst: three refund requests by one person on one day.
    for minute in (5, 25, 45):
        sale = b.counter_sale(ANTIPOLO, 1002, d(11, 26))
        b.refund(order=sale, qty=1, requested_by=1001, at=manila(d(11, 26), 19, minute))
    # Void burst: three sales voided on one day, each requested by Ben.
    for minute in (10, 20, 30):
        at = manila(d(11, 27), 12, minute)
        b.order(location=ANTIPOLO, cashier=1002, at=at, lines=[(JAR, 1)], status="Voided", updated=at + timedelta(minutes=20),
                history=[{"new_status": "Void Requested", "changed_by": 1002, "created_utc": iso(at + timedelta(minutes=5))},
                         {"new_status": "Voided", "changed_by": 1001, "created_utc": iso(at + timedelta(minutes=20))}])
    # Dino, with few sales, asks to void four of them in a month.
    for dd in (10, 14, 19, 24):
        at = manila(d(11, dd), 13, 0)
        b.order(location=ANTIPOLO, cashier=1004, at=at, lines=[(POUCH, 1)], status="Voided", updated=at + timedelta(minutes=15),
                history=[{"new_status": "Void Requested", "changed_by": 1004, "created_utc": iso(at + timedelta(minutes=2))},
                         {"new_status": "Voided", "changed_by": 1001, "created_utc": iso(at + timedelta(minutes=15))}])

    return {**base(until, days), "orders": b.orders, "refunds": b.refunds}


def model_scenario() -> dict:
    # Training ends 1 Dec 2026, 8 am Manila; held-out orders come after it.
    trained_until = datetime(2026, 12, 1, 0, 0, tzinfo=UTC)
    b = Builder(seed=4949)
    day = datetime(2026, 12, 1) - timedelta(days=178)
    while day < datetime(2026, 12, 1):
        for _ in range(b.rng.randint(2, 4)):
            b.counter_sale(ANTIPOLO, b.rng.choice([1001, 1002, 1003]), day, senior=b.rng.random() < 0.05)
        if b.rng.random() < 0.6:
            hour = b.rng.choice([8, 12, 19, 20, 21, 22])
            qty = b.rng.choice([1, 2, 2, 3, 4])
            b.order(location=ANTIPOLO, cashier=0, at=manila(day, hour, b.rng.randrange(60)),
                    lines=[(b.rng.choice([JAR, TUB]), qty)], order_type="Online", source="Ecommerce")
        day += timedelta(days=1)
    history_count = len(b.orders)

    held = datetime(2026, 12, 2)
    held_out = [
        ("ordinary-store", dict(location=ANTIPOLO, cashier=1001, at=manila(held, 11, 15), lines=[(JAR, 1)])),
        ("ordinary-online", dict(location=ANTIPOLO, cashier=0, at=manila(held, 20, 5), lines=[(JAR, 2)], order_type="Online", source="Ecommerce")),
        # A one-jar walk-in sale at a price far below the shelf price, rung up at 2 am with a discount.
        ("odd-store", dict(location=ANTIPOLO, cashier=1002, at=manila(held, 2, 40), lines=[(JAR, 1)], senior=True, price={JAR: 25.0})),
        # A single-jar online order placed at noon: small, but an unusual combination for the online channel.
        ("odd-online", dict(location=ANTIPOLO, cashier=0, at=manila(held, 12, 15), lines=[(JAR, 1)], order_type="Online",
                            source="Ecommerce")),
        # Same order shape twice, so each channel's model scores it.
        ("same-shape-store", dict(location=ANTIPOLO, cashier=1001, at=manila(held, 21, 30), lines=[(TUB, 4)])),
        ("same-shape-online", dict(location=ANTIPOLO, cashier=0, at=manila(held, 21, 30), lines=[(TUB, 4)], order_type="Online", source="Ecommerce")),
    ]
    labels = {}
    for label, kwargs in held_out:
        labels[label] = b.order(**kwargs)["id"]

    scenario = {**base(datetime(2026, 12, 2, 16, 0, tzinfo=UTC), 2), "orders": b.orders, "refunds": b.refunds}
    scenario["trained_until_utc"] = iso(trained_until)
    scenario["history_order_count"] = history_count
    scenario["held_out"] = labels
    return scenario


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    for name, scenario in (("rules-scenario.json", rules_scenario()), ("model-scenario.json", model_scenario())):
        (OUT_DIR / name).write_text(json.dumps(scenario, indent=1), encoding="utf-8")
        print(f"{name}: {len(scenario['orders'])} orders, {len(scenario['refunds'])} refunds")


if __name__ == "__main__":
    main()
