# Discovery brief: Ladle & Loom support agent

Lesson 19.1. One page, written before any code. Copy it for your own capstone and fill in every line.

**Customer.** Ladle & Loom, a small online shop (kitchen things and home textiles). Two support staff,
about 400 tickets a week, most of them "where is my order", "how long does a refund take", and damaged items.

**Problem.** Replies take a day on average. Damaged-item refunds wait for a person to check the order and the
policy by hand.

**Success metric.** 60% of tickets answered without a person, with no wrong answers on the golden set; damaged-item
refunds proposed within a minute and approved by a person within one business day.

**Constraints.**
- Every refund is approved by a person. The agent never moves money on its own.
- Customers only ever see their own orders.
- The agent acts only for the signed-in customer, with narrow permission that expires. The desk can check a sign-in
  but can't create one.
- Autonomy level: ask (a person approves every refund). Every action goes in an audit log that shows any edit made
  without the audit key.
- Card numbers and other personal data never reach the model.
- Answers come from the help centre, with a citation, or say a person will follow up.
- Budget, per ticket: under $0.01 in model costs on average, and 95% of replies within 8 seconds. At about 400
  tickets a week that's under $20 a month, inside the owner's limit of $50. These two numbers are design inputs:
  they decide the model, how many calls a ticket may take, and what gets answered with no model at all. The release
  gate checks them (`data/budget.json`), and the day-one report watches them.

**Walking skeleton (week 1).** One endpoint that takes a ticket and returns an answer with a citation, or a refund
proposal waiting for approval. A golden set of 7 cases and the budget check. Deployed to one environment.

**Out of scope (for now).** Exchanges, multi-language support, phone and chat channels, changing an order.

**Risks.** Prompt injection through tickets and articles; another customer's data leaking; cost from bot traffic.
Each has a defence and a test (sections 16 and 5). A slow or costly model: the budget line in the gate.
