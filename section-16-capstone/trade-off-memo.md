# Trade-off memo: Ladle & Loom support agent

Lesson 19.7. One page for a non-technical reader: the owner of the shop. No jargon.

**What we built.** An assistant that answers common support questions from your help centre and prepares refunds
for damaged items. A person on your team approves every refund with one click, and the record shows who it was.

**What it does well.** It answers "how long does a refund take?" in a few seconds, pointing to the help article it
used, and "where is my order?" from your order records. It can't ask for a refund without first looking the order up: the system refuses the
request until it has. It refunds an order at most once however many times the customer writes in, nobody can approve
their own refund, and it only ever shows a customer their own orders. It doesn't even say whether an
order number belongs to someone else.

**What we chose not to do, and why.**
- *It doesn't issue refunds by itself.* That would save your team a click, but one mistake costs real money and trust.
  It's one setting, so we can revisit after three months of approvals with no corrections, starting with refunds under
  a small limit.
- *It doesn't answer questions the help centre doesn't cover.* It hands those to a person instead of guessing. If the
  same question keeps coming up, add an article and it can answer it.
- *It uses a small, fast model for every question,* and a bigger one only when a check holds back a reply. On our
  tests the small one stayed far inside the budget. It also failed some of our checks in ways worth reading (below), so
  we keep watching it.

**What it costs.** On a run of our release checks on 6 December, the small model cost about $0.0004 per ticket and
95% of replies took under 5 seconds. At about 400 tickets a week that's under $1 a month in model costs, plus hosting, far inside the
budget we agreed at the start (under a cent a ticket, and most replies within 8 seconds). The release checks measure
both numbers before every change goes out, and a daily limit per customer stops a runaway script from running up the
bill.

**What our checks found.** On that run the assistant passed every test of misuse but one. The one it failed was about
wording, not safety: it worded "I can't find that order" differently for someone else's order and for one that doesn't
exist, so the test can't show the two look the same. A separate test, not about misuse, asked whether a paid refund was
approved yet; the answer was right ("Yes, it's approved", with the amount) but didn't use the word the test looks for.
A customer who wrote again after a refund was paid was told it was paid. The automatic grader marked five answers
wrong, one of them a fixed message the assistant doesn't even write. We read those, and the grader gets better
examples before we rely on it.

**What you can check yourself.** Every answer and every action is written to a log, with which customer it was for and
who approved each refund. Editing an entry, reordering entries or removing one from the middle shows up, unless
whoever did it also holds the log's secret key. Removing the newest entries doesn't show up on its own. So the key
belongs in a locked store, and when we go live a copy of the log should go to storage nobody can overwrite. Card
numbers written the usual ways (in groups with spaces, dots or dashes, or all run together) are replaced by their last
four digits before the AI model sees the message; a card number written some other way could still get through.

**How we'll know it's working.** Every morning, a short report from that log: cost per ticket, how long replies took,
how many went to a person and why, refunds waiting, any refund payment the provider never confirmed, and a few answers someone on your team has read. Every week: the
share of tickets answered without a person, refunds approved without changes, and any wrong answer, which becomes a
new test case.

**What we need from you.** Who approves refunds, and how fast; and two hours to review the first week's answers.
