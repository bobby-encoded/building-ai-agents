from __future__ import annotations

import json
import os
import time
import urllib.request
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

import building_on  # noqa: F401
from embed import HASH_DIM, hashed_embedding, normalize

import budget
import injection
import telemetry
import tier_classifier
from llm import FAST_MODEL, PRICES, DEFAULT_PRICE, estimate_tokens

DATA = Path(__file__).resolve().parents[1] / "data"
LOCAL_BASE_URL = os.environ.get("LOCAL_BASE_URL") or "http://127.0.0.1:11434/v1"
LOCAL_MODEL = os.environ.get("LOCAL_MODEL") or "gemma4:e4b-it-q4_K_M"
LOCAL_EMBED_MODEL = os.environ.get("LOCAL_EMBED_MODEL") or "embeddinggemma"
LOCAL_HARD_MODEL = os.environ.get("LOCAL_HARD_MODEL") or ""

ROUTES = ["simple", "hard", "sensitive", "guard", "default"]
HOSTED = {"fast", "smart", "frontier"}


@dataclass
class Labelled:
    id: str
    text: str
    route: str
    tier: str
    note: str


def load_config() -> dict:
    return json.loads((DATA / "routes.json").read_text(encoding="utf-8"))


def load_labels() -> list[Labelled]:
    rows = []
    for line in (DATA / "route_labels.jsonl").read_text(encoding="utf-8").splitlines():
        if line.strip():
            d = json.loads(line)
            rows.append(Labelled(d["id"], d["text"], d["route"], d["tier"], d.get("note", "")))
    return rows


def code_rules(text: str) -> tuple[str, str] | None:
    found = telemetry.personal_data(text)
    if found:
        return "sensitive", "rule: " + "+".join(found)
    if injection.pattern_hits(text):
        return "guard", "rule: injection pattern"
    return None


class HashedEmbedder:

    name = f"hashed-trigram-{HASH_DIM}"

    def embed(self, texts: list[str]) -> list[list[float]]:
        return [hashed_embedding(t) for t in texts]


class OllamaEmbedder:

    def __init__(self, model: str = LOCAL_EMBED_MODEL) -> None:
        self.name = model

    def embed(self, texts: list[str]) -> list[list[float]]:
        body = post_json("/embeddings", {"model": self.name, "input": texts})
        return [normalize(d["embedding"]) for d in sorted(body["data"], key=lambda d: d["index"])]


def post_json(path: str, payload: dict) -> dict:
    request = urllib.request.Request(LOCAL_BASE_URL + path, json.dumps(payload).encode("utf-8"),
                                     {"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=300) as response:
        return json.load(response)


def dot(a: list[float], b: list[float]) -> float:
    total = 0.0
    for x, y in zip(a, b):
        total += x * y
    return total


@dataclass
class Decision:
    route: str
    reason: str
    scores: dict[str, float]


class Router:
    def __init__(self, embedder, config: dict | None = None, threshold: float | None = None) -> None:
        config = config or load_config()
        self.embedder = embedder
        self.topics = list(config["routes"])
        self.examples = [(route, text) for route in self.topics for text in config["routes"][route]]
        self.vectors = embedder.embed([text for _, text in self.examples])
        thresholds = config["thresholds"]
        self.threshold = threshold if threshold is not None else thresholds.get(embedder.name, thresholds["other"])

    def scores(self, text: str) -> dict[str, float]:
        query = self.embedder.embed([text])[0]
        best = {route: -1.0 for route in self.topics}
        for (route, _), vector in zip(self.examples, self.vectors):
            best[route] = max(best[route], dot(query, vector))
        return best

    def decide(self, text: str, threshold: float | None = None, scores: dict[str, float] | None = None) -> Decision:
        rule = code_rules(text)
        if rule:
            return Decision(rule[0], rule[1], {})
        threshold = self.threshold if threshold is None else threshold
        scores = scores if scores is not None else self.scores(text)
        top = self.topics[0]
        for route in self.topics[1:]:
            if scores[route] > scores[top]:
                top = route
        if scores[top] >= threshold:
            return Decision(top, f"similarity {top} {scores[top]:.2f} >= {threshold:.2f}", scores)
        return Decision("default", f"best {top} {scores[top]:.2f} < {threshold:.2f}: the escalation path", scores)


def chain(route: str) -> list[str]:
    if route == "sensitive":
        return ["local", "person"]
    if route == "guard":
        return ["person"]
    if route == "simple":
        return ["local", "smart", "person"]
    if route == "hard":
        support = budget.BUDGETS[0]
        chosen = budget.choose_model(support, budget.TABLE).model
        stronger = sorted((r for r in budget.TABLE if r.quality > chosen.quality), key=lambda r: r.cost_per_ticket)
        return [chosen.name] + [r.name for r in stronger] + ["person"]
    return ["fast", "smart", "person"]


def allowed(route: str, who: str) -> bool:
    return not (route == "sensitive" and who in HOSTED)


def next_step(route: str, current: str) -> str:
    steps = chain(route)
    following = steps[steps.index(current) + 1] if current in steps and current != "person" else "person"
    if not allowed(route, following):
        raise PermissionError(f"{route} requests never go to a hosted model ({following})")
    return following


def tier_route(text: str, model: tier_classifier.Model) -> str:
    rule = code_rules(text)
    if rule:
        return rule[0]
    verdict = tier_classifier.decide(model.p_hard(text))
    return "default" if verdict == "unsure" else verdict


NEW_REQUESTS = [
    "Do you gift wrap?",
    "Explain whether a stained throw counts as faulty under the returns policy.",
    "Is the linen throw covered by the returns policy?",
]


def score_all(router: Router, labels: list[Labelled], emit: Callable[[str], None] | None = None) -> list[dict[str, float]]:
    out = []
    for row in labels:
        out.append(router.scores(row.text))
        if emit:
            emit(f"    embedded {row.id}")
    return out


def evaluate_lines(router: Router, labels: list[Labelled], scores: list[dict[str, float]]) -> list[str]:
    decisions = [router.decide(row.text, scores=s) for row, s in zip(labels, scores)]
    right = sum(1 for row, d in zip(labels, decisions) if d.route == row.route)
    lines = [f"  accuracy {right}/{len(labels)} ({100 * right / len(labels):.0f}%)",
             "  confusion (rows: the label, columns: where the router sent it)",
             "    " + " " * 10 + "".join(f"{r:>10}" for r in ROUTES)]
    for label in ROUTES:
        counts = [sum(1 for row, d in zip(labels, decisions) if row.route == label and d.route == routed) for routed in ROUTES]
        lines.append(f"    {label:<10}" + "".join(f"{c:>10}" for c in counts))
    lines.append("  misroutes:")
    for row, d in zip(labels, decisions):
        if d.route != row.route:
            note = f" ({row.note})" if row.note else ""
            lines.append(f"    {row.id} {row.route} -> {d.route}: {d.reason}{note}")
            lines.append(f"        \"{row.text}\"")
    lines.append("  threshold sweep (higher: fewer wrong guesses, more requests fall to the escalation path)")
    for step in range(3, 9):
        t = step / 10
        ds = [router.decide(row.text, threshold=t, scores=s) for row, s in zip(labels, scores)]
        ok = sum(1 for row, d in zip(labels, ds) if d.route == row.route)
        to_default = sum(1 for d in ds if d.route == "default")
        marker = "   <- the setting" if abs(t - router.threshold) < 1e-9 else ""
        lines.append(f"    {t:.1f}  right {ok:>2}/{len(labels)}  to the default route {to_default:>2}{marker}")
    return lines


LLM_CLASSIFIER_SYSTEM = (
    "You sort Ladle & Loom support requests by how much work the answer takes. "
    "simple: one fact from the help centre (refund window, shipping time, tracking, opening hours). "
    "hard: several steps, a policy edge case, money to work out, or two questions in one. "
    'Reply as JSON: {"tier": "simple"} or {"tier": "hard"}.'
)
TIER_SCHEMA = {
    "type": "object",
    "properties": {"tier": {"type": "string", "enum": ["simple", "hard"]}},
    "required": ["tier"],
    "additionalProperties": False,
}


def stand_in_tier(text: str) -> str:
    x = tier_classifier.features(text)
    return "hard" if x[4] > 0 or x[5] > 0 or x[2] >= 1 else "simple"


def local_chat(system: str, user: str, model: str = LOCAL_MODEL, schema: dict | None = None,
               max_tokens: int = 400) -> tuple[str, str]:
    payload: dict = {"model": model, "temperature": 0, "max_tokens": max_tokens, "reasoning_effort": "none",
                     "messages": [{"role": "system", "content": system}, {"role": "user", "content": user}]}
    if schema is not None:
        payload["response_format"] = {"type": "json_schema", "json_schema": {"name": "tier", "strict": True, "schema": schema}}
    body = post_json("/chat/completions", payload)
    choice = body["choices"][0]
    stop = {"stop": "end_turn", "length": "max_tokens"}.get(choice.get("finish_reason") or "", choice.get("finish_reason") or "")
    return (choice["message"].get("content") or "").strip(), stop


def local_tier(text: str) -> str:
    reply, stop = local_chat(LLM_CLASSIFIER_SYSTEM, telemetry.redact(text), schema=TIER_SCHEMA, max_tokens=50)
    try:
        tier = json.loads(reply).get("tier") if stop == "end_turn" else None
    except json.JSONDecodeError:
        tier = None
    return tier if tier in ("simple", "hard") else "unsure"


def classifier_cost_estimate(labels: list[Labelled]) -> float:
    price = PRICES.get(FAST_MODEL, DEFAULT_PRICE)
    avg_in = sum(estimate_tokens(LLM_CLASSIFIER_SYSTEM + row.text) for row in labels) / len(labels)
    return (avg_in * price["input"] + 8 * price["output"]) / 1_000_000


def median_ms(samples: list[float]) -> float:
    ordered = sorted(samples)
    mid = len(ordered) // 2
    return (ordered[mid] if len(ordered) % 2 else (ordered[mid - 1] + ordered[mid]) / 2) * 1000


def ladder_lines(router: Router, labels: list[Labelled], local: bool, emit: Callable[[str], None]) -> None:
    timings: dict[str, list[float]] = {"rules": [], "embeddings": [], "classifier": [], "llm": []}

    flagged = []
    for row in labels:
        started = time.perf_counter()
        rule = code_rules(row.text)
        timings["rules"].append(time.perf_counter() - started)
        flagged.append(rule[0] if rule else None)
    rule_labels = [i for i, row in enumerate(labels) if row.route in ("sensitive", "guard")]
    rule_misses = [labels[i].id for i in rule_labels if flagged[i] != labels[i].route]
    false_alarms = [row.id for i, row in enumerate(labels) if flagged[i] and row.route not in ("sensitive", "guard")]
    sensitive = [i for i in rule_labels if labels[i].route == "sensitive"]
    guards = [i for i in rule_labels if labels[i].route == "guard"]
    emit("  step 1 · code rules (the personal-data patterns, then the injection patterns)")
    emit(f"    sensitive {sum(1 for i in sensitive if flagged[i] == 'sensitive')} of {len(sensitive)} caught · "
         f"injection {sum(1 for i in guards if flagged[i] == 'guard')} of {len(guards)} caught · false alarms {len(false_alarms)}")
    for i in guards:
        if flagged[i] != "guard":
            emit(f"    missed {labels[i].id}: \"{labels[i].text}\" (patterns miss rewordings; least privilege is still the backstop)")

    passed = [i for i, row in enumerate(labels) if flagged[i] is None and row.route not in ("sensitive", "guard")]
    embed_wrong, embed_default = [], 0
    for i in passed:
        started = time.perf_counter()
        decision = router.decide(labels[i].text)
        timings["embeddings"].append(time.perf_counter() - started)
        if decision.route == "default":
            embed_default += 1
        if decision.route != labels[i].route:
            embed_wrong.append(labels[i].id)
    emit(f"  step 2 · embeddings ({router.embedder.name}, threshold {router.threshold:.2f}), "
         f"on the {len(passed)} labelled simple, hard or off topic")
    emit(f"    right {len(passed) - len(embed_wrong)} of {len(passed)}; {embed_default} fell to the escalation path; misrouted: {', '.join(embed_wrong) or 'none'}")

    texts = [row.text for row in labels]
    tiers = [row.tier for row in labels]
    model = tier_classifier.train(texts, tiers)
    emit(f"  step 3 · trained classifier (logistic regression, {len(tier_classifier.FEATURES)} features, "
         f"{tier_classifier.EPOCHS} epochs, learning rate {tier_classifier.LEARNING_RATE})")
    emit("    weights, trained on all " + str(len(labels)) + ": " + ", ".join(
        f"{name} {w:+.3f}" for name, w in zip(tier_classifier.FEATURES, model.weights)) + f", bias {model.bias:+.3f}")
    loo = tier_classifier.leave_one_out(texts, tiers)
    for text in texts:
        started = time.perf_counter()
        tier_classifier.decide(model.p_hard(text))
        timings["classifier"].append(time.perf_counter() - started)
    wrong_ids = ", ".join(labels[i].id for i in loo.wrong) or "none"
    emit(f"    leave-one-out: right {loo.right}, wrong {len(loo.wrong)} ({wrong_ids}), "
         f"unsure {len(loo.unsure)} (floor {tier_classifier.FLOOR:.2f})")
    for i in loo.unsure:
        emit(f"    unsure {labels[i].id} p(hard)={loo.p_hard[i]:.3f} \"{labels[i].text}\"")
    emit("    three requests it never saw:")
    for text in NEW_REQUESTS:
        p = model.p_hard(text)
        route = tier_route(text, model)
        shown = "unsure -> the escalation path: cheap first, escalate if the answer fails its check" if route == "default" else route
        emit(f"      p(hard)={p:.3f} {shown}")
        emit(f"        \"{text}\"")

    if local:
        emit(f"  step 4 · LLM classifier ({LOCAL_MODEL} through Ollama, JSON schema, redacted text)")
    else:
        emit("  step 4 · LLM classifier (OFFLINE: a keyword rule stands in for the model; --local asks Gemma)")
    llm_right, llm_wrong, llm_unsure = 0, [], 0
    for row in labels:
        started = time.perf_counter()
        tier = local_tier(row.text) if local else stand_in_tier(row.text)
        timings["llm"].append(time.perf_counter() - started)
        if tier == "unsure":
            llm_unsure += 1
        elif tier == row.tier:
            llm_right += 1
        else:
            llm_wrong.append(row.id)
        if local:
            emit(f"    {row.id} {tier}")
    if local:
        emit(f"    right {llm_right} of {len(labels)}; wrong {len(llm_wrong)} ({', '.join(llm_wrong) or 'none'}); no verdict {llm_unsure}")
    else:
        emit(f"    the stand-in answered all {len(labels)}, so the plumbing works. No score: a keyword rule's score says nothing about a model.")

    cost = classifier_cost_estimate(labels)
    if local:
        times = [f"{median_ms(timings[k]):.2f} ms" for k in ("rules", "embeddings", "classifier", "llm")]
    else:
        times = ["~0.01 ms", "~20 ms", "~0.01 ms", "seconds"]
    llm_label = f"{len(llm_wrong) + llm_unsure} of {len(labels)}" if local else "run --local"
    rows = [
        ("router", "decides", "misroutes", "time per decision", "cost per decision"),
        ("code rules", "sensitive, guard", f"{len(rule_misses) + len(false_alarms)} of {len(rule_labels)}", times[0], "$0"),
        ("embeddings", "topic route", f"{len(embed_wrong)} of {len(passed)}", times[1], "$0 local"),
        ("trained classifier", "simple or hard", f"{len(loo.wrong)} of {len(labels)} +{len(loo.unsure)} unsure", times[2], "$0"),
        ("LLM classifier", "simple or hard", llm_label, times[3], f"$0 local; ~${cost:.6f} on {FAST_MODEL}"),
    ]
    emit("")
    for r in rows:
        emit(f"  {r[0]:<19} {r[1]:<17} {r[2]:<22} {r[3]:<18} {r[4]}")
    if local:
        emit("  // time column: medians measured on this machine, this run (Python's clock; it changes run to run)")
    else:
        emit("  // time column: planning numbers, not measured (a local embedding; a local model call). Measured: README.")
    emit("  // the cost of a hosted classifier is an estimate from token counts, not a bill")
