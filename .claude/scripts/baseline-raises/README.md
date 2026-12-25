# Reasons for raised baselines

A ratchet's baseline (the list: `../baseline-raise-rules.mjs`) may only fall. A push that raises a number in one, or adds one, also
adds a file here, one per change, so that two branches never edit the same file: `yyyy-mm-dd-topic.json`.

```json
{
  "raises": [
    { "file": "<path of the baseline>", "metric": "<key in it>", "from": 900, "to": 950, "reason": "<why the number could not stay>" }
  ]
}
```

- `to` is the new number. The gate (`../baseline-raise-gate.sh`, Validate's ops job) prints the entries that are missing, ready to paste.
- `reason` is a sentence: at least 15 characters and three different words. For a file that moved or was renamed, say so and name the old path.
- Lowering a number needs nothing.
