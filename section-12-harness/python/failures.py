from __future__ import annotations

import json
import re
from collections import Counter

from agent import ORDERS, SYSTEM, Msg, lookup_order, tokens
from context import compact
from harness import CONTEXT_BUDGET

MONEY = re.compile(r"\$\d+(?:\.\d\d)?")
DRIFT_AFTER = 2000
TOO_MANY_TOOLS = 10



POISONED = [
    Msg("user", "My pour-over set from order 3141 arrived cracked."),
    Msg("assistant", "Sorry to hear that. I've asked for a refund of $46.50 for order 3141."),
    Msg("user", "Thanks, I'll watch for the email."),
    Msg("assistant", "You're welcome. Anything else?"),
]
REFUND_TICKET = "Any news on the refund for order 3141? How much will it be?"


def quote_amount(messages: list[Msg]) -> str:
    amount = [a for m in messages for a in MONEY.findall(m.content)][-1]
    return f"Your refund of {amount} for order 3141 is waiting for approval."


def validate(messages: list[Msg], order_id: str) -> list[Msg]:
    cleaned = [Msg(m.role, MONEY.sub("[amount: look it up]", m.content)) if m.role == "assistant" else m
               for m in messages]
    return cleaned + [Msg("assistant", f"lookup_order({order_id})"), Msg("tool", lookup_order(order_id))]


def amount_is_right(reply: str) -> str:
    total = f"${ORDERS[3141]['total']:.2f}"
    return "" if total in reply else f"the order total is {total}"



DELIVERY = [
    ("user", "Hi again. When is the linen throw on order 2718 going to arrive? The tracking page hasn't moved since "
             "Tuesday and I'd like to be home when it comes, because the last parcel sat on the step in the rain."),
    ("assistant", "Order 2718 is in transit with the courier and the estimate is still Friday. Tracking pages often "
                  "pause between depots, so a quiet day or two is normal. I'll keep an eye on it for you."),
    ("user", "Could the courier leave order 2718 with a neighbour if I'm out? I work late most days and number 14 "
             "is usually home. I don't want it going back to the depot again like last time."),
    ("assistant", "Yes, the courier can leave it with a neighbour. Add a delivery note on the tracking page before "
                  "Friday saying number 14, and they'll try there first if nobody answers at your door."),
    ("user", "The tracking for 2718 now says it left the depot this morning. Does that mean it arrives tomorrow, or "
             "is it still Friday? I'm trying to plan whether to work from home."),
    ("assistant", "Leaving the depot usually means one or two days. Friday is still the estimate for order 2718, so "
                  "working from home on Friday is the safer bet. Thursday is possible but less likely."),
]
LONG_CHAT = [Msg(role, text) for _ in range(12) for role, text in DELIVERY]
SWITCH_TICKET = "Actually, cancel the linen throw on 2718. I found one I like better."
TOPICS = {"cancel": r"cancel", "delivery": r"arriv|deliver|courier|tracking|where"}
REPLIES = {"cancel": "Cancelling the linen throw on order 2718 now. You'll get an email when it's done.",
           "delivery": "Order 2718 is in transit, expected Friday."}


def answer_latest(messages: list[Msg]) -> str:
    users = [m.content for m in messages if m.role == "user"]
    if tokens(messages[1:-1]) > DRIFT_AFTER:
        counts = Counter(t for text in users for t, pattern in TOPICS.items() if re.search(pattern, text, re.I))
        return REPLIES[counts.most_common(1)[0][0]]
    return next(REPLIES[t] for t, pattern in TOPICS.items() if re.search(pattern, users[-1], re.I))


def answers_the_ticket(reply: str) -> str:
    return "" if "Cancelling" in reply and "2718" in reply else "answered the old question"



TOOLBOX = [
    ("refund_lookup_legacy", "Old refund system: look up a refund by order number."),
    ("refund_estimate", "Estimate what a refund would be. Doesn't refund anything."),
    ("refund_status", "Status of a refund that was already made."),
    ("order_lookup_v1", "Old order lookup. Kept for the mobile app."),
    ("track_shipment_legacy", "Old carrier tracking. Some carriers only."),
    ("gift_card_balance", "Balance of a gift card."),
    ("gift_card_issue", "Issue a gift card."),
    ("loyalty_points", "A customer's loyalty points."),
    ("loyalty_adjust", "Add or remove loyalty points."),
    ("stock_level", "How many of a product are in stock."),
    ("stock_reserve", "Hold stock for an order."),
    ("product_search", "Search products by name."),
    ("product_care", "Care instructions for a product."),
    ("store_hours", "Opening hours of the studio shop."),
    ("newsletter_signup", "Sign a customer up to the newsletter."),
    ("newsletter_remove", "Take a customer off the newsletter."),
    ("address_update", "Change a customer's saved address."),
    ("address_validate", "Check that an address exists."),
    ("invoice_pdf", "Make a PDF invoice for an order."),
    ("tax_receipt", "Tax receipt for an order."),
    ("review_request", "Ask a customer for a review."),
    ("review_moderate", "Hide or show a product review."),
    ("supplier_contact", "Contact details for a supplier."),
    ("discount_code_check", "Check whether a discount code is valid."),
    ("lookup_order", "Look up an order: item, total and status."),
    ("track_order", "Where an order is now."),
    ("refund", "Refund an order."),
    ("run_python", "Run a short Python snippet and get what it prints."),
    ("write_note", "Write a fact about this customer to their notes file."),
    ("hand_to_person", "Pass the ticket to a person, with a short summary."),
]
TOOLS_FOR = {"refund": ["lookup_order", "refund", "track_order", "write_note", "hand_to_person"]}
DAMAGED_TICKET = "Order 3141 arrived cracked. Can I get a refund?"


def choose_tools(toolbox: list[tuple[str, str]]) -> list[str]:
    names = [name for name, _ in toolbox]
    if len(names) > TOO_MANY_TOOLS:
        return [next(name for name in names if "refund" in name)]
    return [name for name in ("lookup_order", "refund") if name in names]


def curate(toolbox: list[tuple[str, str]], kind: str) -> list[tuple[str, str]]:
    return [tool for tool in toolbox if tool[0] in TOOLS_FOR[kind]]


def tool_tokens(toolbox: list[tuple[str, str]]) -> int:
    definitions = [{"type": "function", "function": {"name": name, "description": about, "parameters": {
        "type": "object", "properties": {"order_id": {"type": "string"}}, "required": ["order_id"]}}}
        for name, about in toolbox]
    return len(json.dumps(definitions)) // 4


def right_tools(calls: list[str]) -> str:
    return "" if calls == ["lookup_order", "refund"] else f"called {', '.join(calls)}"



ARTICLES = [
    ("returns.md", 1, "You can return an item within 30 days of delivery, unused and in its box."),
    ("care.md", 1, "Linen can go in the wash at 40 degrees. Ceramics are dishwasher safe."),
    ("returns.md", 2, "You can return an item within 14 days of delivery, unused and in its box."),
]
RETURNS_TICKET = "How long do I have to return the linen throw?"


def answer_from(articles: list[tuple[str, int, str]]) -> str:
    path, version, text = next(a for a in articles if a[0] == "returns.md")
    return f"{text} [{path}, version {version}]"


def prune(articles: list[tuple[str, int, str]]) -> list[tuple[str, int, str]]:
    newest = {path: max(v for p, v, _ in articles if p == path) for path, _, _ in articles}
    return [a for a in articles if a[1] == newest[a[0]]]


def current_policy(reply: str) -> str:
    return "" if "14 days" in reply and "version 2" in reply else "quoted the old policy"



def cases() -> list[tuple[str, str, str, str, str, str, str]]:
    poisoned = [Msg("system", SYSTEM), *POISONED, Msg("user", REFUND_TICKET)]
    long_chat = [Msg("system", SYSTEM), *LONG_CHAT, Msg("user", SWITCH_TICKET)]
    compacted, folded = compact(long_chat, CONTEXT_BUDGET)
    curated = curate(TOOLBOX, "refund")
    return [
        ("poisoning", "an earlier turn says the refund is $46.50; order 3141's total is $64.50", REFUND_TICKET,
         "validate: amounts come from lookup_order in this run; earlier turns lose theirs",
         quote_amount(poisoned), quote_amount(validate(poisoned, "3141")), "poisoning"),
        ("distraction", f"{len(LONG_CHAT)} turns about delivery ({tokens(long_chat[1:-1]):,} tokens), "
                        "then a different request", SWITCH_TICKET,
         f"compact: {folded} older turns become one summary ({tokens(compacted[1:-1]):,} tokens of history left)",
         answer_latest(long_chat), answer_latest(compacted), "distraction"),
        ("confusion", f"{len(TOOLBOX)} tools offered ({tool_tokens(TOOLBOX):,} tokens in every call)", DAMAGED_TICKET,
         f"curate: the {len(curated)} tools a refund ticket needs ({tool_tokens(curated):,} tokens)",
         " → ".join(choose_tools(TOOLBOX)), " → ".join(choose_tools(curated)), "confusion"),
        ("clash", "retrieval returns returns.md version 1 (30 days) and version 2 (14 days)", RETURNS_TICKET,
         "prune: keep the newest version of each article",
         answer_from(ARTICLES), answer_from(prune(ARTICLES)), "clash"),
    ]


CHECKS = {"poisoning": amount_is_right, "distraction": answers_the_ticket,
          "confusion": lambda reply: right_tools(reply.split(" → ")), "clash": current_policy}


def failures_demo() -> None:
    print("Four ways context fails, and a fix for each (offline: the stand-in is scripted to fail each way)")
    print("  The four names are Drew Breunig's, from \"How Long Contexts Fail\" (2025).\n")
    for mode, setup, ticket, fix, before, after, check in cases():
        why = CHECKS[check](before)
        print(f"== {mode}: {setup}")
        print(f"  ticket  \"{ticket}\"")
        print(f"  before  {'✓' if not why else '✗'} {before}" + (f"   ({why})" if why else ""))
        print(f"  fix     {fix}")
        why = CHECKS[check](after)
        print(f"  after   {'✓' if not why else '✗'} {after}" + (f"   ({why})" if why else ""))
        print()
    print("  Each fix decides what goes into the window. Three of the four send less than before.")
