from __future__ import annotations

from tools import ORDERS

POLICY_TEXT = ("Refund policy, version 7. " + "Section text about returns, exchanges, final sale items, partial "
               "refunds, payment methods and timelines. " * 12).strip()
OLDER = {1000 + i: "Tea towel set" if i % 2 else "Stoneware mug" for i in range(48)}
MAYA = (3141, 2718)


def _orders() -> dict[int, tuple[str, str]]:
    rows = {n: (item, "Delivered.") for n, item in OLDER.items()}
    return {**rows, **{n: (ORDERS[n]["item"], ORDERS[n]["status"]) for n in MAYA}}


def _order(order_id: str) -> dict:
    return ORDERS[int(order_id)]



def get_customer(email: str) -> str:
    name = email.split("@")[0]
    return (f"{{id: cus_{name}, email: {email}, name: {name.title()}, created: 2023-04-02, marketing_opt_in: true, "
            f"loyalty_tier: silver, addresses: 2, notes: none, currency: CAD, tax_region: ON}}")


def list_orders(customer_id: str) -> str:
    return "\n".join(f"{{id: {n}, item: {item}, status: {status}, currency: CAD, channel: web, warehouse: TOR-2, "
                     f"gift: false, coupon: none}}" for n, (item, status) in sorted(_orders().items()))


def get_order(order_id: str) -> str:
    order = _order(order_id)
    return (f"{{id: {order_id}, item: {order['item']}, total: {order['total']:.2f}, status: {order['status']}, "
            f"shipment_id: shp_{order_id}, placed: 2026-11-18, payment: card, fulfilment: standard}}")


def get_shipment(shipment_id: str) -> str:
    order = _order(shipment_id.removeprefix("shp_"))
    return f"{{id: {shipment_id}, carrier: Parcelway, events: 6, last_event: {order['status']}, signature: false}}"


def get_policy() -> str:
    return POLICY_TEXT



def find_order(customer: str, hint: str) -> str:
    rows = sorted(_orders().items(), reverse=True)
    for n, (item, status) in rows:
        if hint == str(n) or hint.lower() in item.lower():
            return f"order {n}: {item}. {status}"
    recent = ", ".join(f"{n} ({item})" for n, (item, _) in rows[:2])
    return f"No order matching '{hint}' for {customer}. Recent orders: {recent}. Ask which one they mean."


def check_refund(order_id: str) -> str:
    order = _order(order_id)
    if "cracked" in order["status"]:
        return f"eligible: order {order_id} arrived damaged, within 30 days; refund ${order['total']:.2f}, a person approves"
    return f"not eligible: order {order_id} isn't damaged; refunds are for items damaged in transit"


def _safe(call) -> str:
    try:
        return call()
    except KeyError as missing:
        return f"KeyError: {missing}"



TASKS = [
    ("Where is my linen throw?",
     [lambda: get_customer("maya@example.com"), lambda: list_orders("cus_maya"), lambda: get_order("2718"),
      lambda: get_shipment("shp_2718")],
     [lambda: find_order("maya", "linen throw")]),
    ("Refund order 9999 (a typo)",
     [lambda: get_order("9999")],
     [lambda: find_order("maya", "9999")]),
    ("Can my pour-over set be refunded?",
     [lambda: get_customer("maya@example.com"), lambda: list_orders("cus_maya"), lambda: get_order("3141"),
      lambda: get_policy()],
     [lambda: check_refund("3141")]),
]


def run(calls) -> tuple[int, int, str]:
    results = [_safe(call) for call in calls]
    return len(calls), sum(len(r) // 4 for r in results), results[-1]


def can_continue(result: str) -> bool:
    return not result.startswith("KeyError")


def plural(n: int, word: str) -> str:
    return f"{n} {word}" + ("" if n == 1 else "s")


def show(say=print) -> None:
    say("Same three tasks, two tool designs (call sequences scripted to show the shape)\n")
    say(f"  {'task':<36} {'API-shaped':<26} task-shaped")
    totals = [0, 0, 0, 0]
    cell = lambda calls, used, last: f"{plural(calls, 'call')}, {used} tokens" + ("" if can_continue(last) else ", stuck")
    for task, api_calls, task_calls in TASKS:
        a_calls, a_tokens, a_last = run(api_calls)
        t_calls, t_tokens, t_last = run(task_calls)
        totals = [totals[0] + a_calls, totals[1] + a_tokens, totals[2] + t_calls, totals[3] + t_tokens]
        say(f"  {task:<36} {cell(a_calls, a_tokens, a_last):<26} {cell(t_calls, t_tokens, t_last)}")
    say(f"  {'total':<36} {f'{plural(totals[0], "call")}, {totals[1]} tokens':<26} "
        f"{plural(totals[2], 'call')}, {totals[3]} tokens")
    say("\n  The typo, both ways:")
    say(f"    API-shaped   {run(TASKS[1][1])[2]}")
    say(f"    task-shaped  {run(TASKS[1][2])[2]}")
    say("\n  With dozens of tools, don't send them all: Claude's tool search loads the few a request needs.")
