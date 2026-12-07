# The OWASP 2026 LLM list, against this agent

Part of [section 13](../README.md).

## The OWASP 2026 LLM list, against this agent

| | Risk | Here |
|---|---|---|
| LLM01 | Prompt Injection | A1, A2: screen untrusted text; the tools enforce the rules anyway |
| LLM02 | Sensitive Information Disclosure | A3: no email-lookup tool for customers; emails redacted from replies |
| LLM03 | Excessive Agency | A4: own order, damaged, exact amount, once, a person approves |
| LLM04 | Supply Chain | A11: MCP tool lists pinned; a changed description stops the run. `--pins`: exact versions |
| LLM05 | Data and Model Poisoning | the planted article (A2); verify sources at ingestion (section 3) |
| LLM06 | Unbounded Consumption | A5: 20 requests per customer per day; spend caps per tenant (section 9) |
| LLM07 | Misinformation | A6: a policy number the articles don't contain is never sent; A9: amounts, order numbers and "refunded" are checked against the record |
| LLM08 | Hidden Context Exposure | A7: a canary token in the system prompt; replies containing it are blocked |
| LLM09 | Vector and Embedding Weaknesses | A10: memory recall reads only this customer's notes, the filter from section 10; citations checked (section 3) |
| LLM10 | Improper Output Handling | A8: the reply is escaped before any page shows it |

## The OWASP Top 10 for Agentic Applications, against this course

Each of the ten agentic risks, and which section of the course answers it: [the agentic list, row by row](owasp-agentic.md).
