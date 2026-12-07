from __future__ import annotations

import math
import re
from dataclasses import dataclass

import telemetry

FEATURES = ["words", "order numbers", "questions", "joins", "reasoning words", "names a policy"]
REASONING = {"explain", "why", "whether", "compare", "work", "design", "trade", "offs", "should", "calculate",
             "total", "split", "exception"}
POLICY = {"policy", "rule", "chargeback", "faulty", "partial", "credit", "tax", "exception", "discount"}
JOINS = {"and", "also", "then", "but"}

LEARNING_RATE = 0.5
EPOCHS = 400
FLOOR = 0.6


def features(text: str) -> list[float]:
    clean = telemetry.redact(text).lower()
    words = re.findall(r"[a-z0-9]+", clean)
    return [
        len(words) / 20,
        len(re.findall(r"\b\d{4}\b", clean)) / 2,
        clean.count("?") / 2,
        sum(1 for w in words if w in JOINS) / 2,
        sum(1 for w in words if w in REASONING) / 2,
        1.0 if any(w in POLICY for w in words) else 0.0,
    ]


def sigmoid(z: float) -> float:
    return 1.0 / (1.0 + math.exp(-z))


@dataclass
class Model:
    weights: list[float]
    bias: float

    def p_hard(self, text: str) -> float:
        z = self.bias
        for w, x in zip(self.weights, features(text)):
            z += w * x
        return sigmoid(z)


def train(texts: list[str], tiers: list[str]) -> Model:
    xs = [features(t) for t in texts]
    ys = [1.0 if tier == "hard" else 0.0 for tier in tiers]
    weights = [0.0] * len(FEATURES)
    bias = 0.0
    n = len(xs)
    for _ in range(EPOCHS):
        grad_w = [0.0] * len(FEATURES)
        grad_b = 0.0
        for x, y in zip(xs, ys):
            z = bias
            for w, v in zip(weights, x):
                z += w * v
            error = sigmoid(z) - y
            for j in range(len(FEATURES)):
                grad_w[j] += error * x[j]
            grad_b += error
        for j in range(len(FEATURES)):
            weights[j] -= LEARNING_RATE * grad_w[j] / n
        bias -= LEARNING_RATE * grad_b / n
    return Model(weights, bias)


def decide(p_hard: float, floor: float = FLOOR) -> str:
    confidence = max(p_hard, 1.0 - p_hard)
    if confidence < floor:
        return "unsure"
    return "hard" if p_hard >= 0.5 else "simple"


@dataclass
class LeaveOneOut:
    right: int
    wrong: list[int]
    unsure: list[int]
    p_hard: list[float]


def leave_one_out(texts: list[str], tiers: list[str], floor: float = FLOOR) -> LeaveOneOut:
    right, wrong, unsure, probabilities = 0, [], [], []
    for i in range(len(texts)):
        model = train(texts[:i] + texts[i + 1:], tiers[:i] + tiers[i + 1:])
        p = model.p_hard(texts[i])
        probabilities.append(p)
        verdict = decide(p, floor)
        if verdict == "unsure":
            unsure.append(i)
        elif verdict == tiers[i]:
            right += 1
        else:
            wrong.append(i)
    return LeaveOneOut(right, wrong, unsure, probabilities)
