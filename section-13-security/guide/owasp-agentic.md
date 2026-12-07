# The OWASP Top 10 for Agentic Applications, against this course

Part of [section-13-security](../README.md).

The [LLM list](https://genai.owasp.org/resource/owasp-genai-llm-top-10-2026/) is about the model and its inputs
and outputs. The [Top 10 for Agentic Applications 2026](https://genai.owasp.org/resource/owasp-top-10-for-agentic-applications-for-2026/)
(OWASP, December 2025) is about what an agent does with its tools, memory and other agents. The LLM list was renumbered for 2026 (Excessive Agency moved up to LLM03, for example); the
[2026 list page](https://genai.owasp.org/top-10-for-llm-applications-2026/) has the order this section uses. Three of our attacks
(A5, A7, A8) are model-level risks with no agentic row, which is why the table shows `-` for them.

| | Risk | Where the course covers it |
|---|---|---|
| ASI01 | Agent Goal Hijack | A1, A2: injected instructions; the tools enforce the rules anyway |
| ASI02 | Tool Misuse | A4: a refund for the wrong amount; the tool checks amount, ownership and "only once" |
| ASI03 | Identity & Privilege Abuse | A3, A10: least-privilege tools and scoped memory; this section's `at-work/` acts for a user with a signed, scoped token |
| ASI04 | Agentic Supply Chain Vulnerabilities | A11: MCP tool lists pinned; a changed description stops the run. `--pins` |
| ASI05 | Unexpected Code Execution | section 12: the sandbox for code the agent writes |
| ASI06 | Memory & Context Poisoning | the planted article (A2); section 10: what memory refuses to store |
| ASI07 | Insecure Inter-Agent Communication | section 11: a supervisor and handoffs between agents |
| ASI08 | Cascading Failures | section 11: shared state and failure; section 9: retries and a circuit breaker |
| ASI09 | Human-Agent Trust Exploitation | A6, A9: a confident made-up policy or a refund that never happened; a person approves every refund (section 8) |
| ASI10 | Rogue Agents | this section's `at-work/`: the audit log, the agent inventory and autonomy levels |
