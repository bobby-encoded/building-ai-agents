# When an article changes

Part of [section 3](../README.md).

## When an article changes

Articles change. When one does, re-index only that file: drop all of its old chunks first, then add
the new ones, so an old answer can't linger. A deleted file (a withdrawn article) just loses its chunks. Each chunk
also carries a short hash of its text, its **version**, so a citation can say exactly which text it came from.
`--reindex` does it on a copy of `docs/`:

```
Question: My order arrived cracked. Can I get a refund?
Index:    33 chunks from 9 articles (a copy of docs/ in a temp folder)

Before:   - Items damaged in transit get a full refund within 30 days of delivery, whether they arrived cracked, broken or dented. [refunds.md#Damaged items@84a9b945]
Edit:     refunds.md, "within 30 days" → "within 14 days"
Re-index: refunds.md only: dropped 4 chunks, added 4
After:    - Items damaged in transit get a full refund within 14 days of delivery, whether they arrived cracked, broken or dented. [refunds.md#Damaged items@476ee1a5]

Withdraw: international.md deleted: dropped 4 chunks, added 0; now 29 chunks from 8 articles
```
