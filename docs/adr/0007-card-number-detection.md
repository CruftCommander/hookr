# 7. Card-number detection

## Context

HookR refuses to store a body that holds a payment card number ([ADR 0006](0006-envelope-and-erasure-index.md), section 3). A refusal is final: HookR drops the payload and answers `202`, so the sender doesn't resend it. A false alarm therefore loses an event.

The first detector (card M3-04) flagged any 13 to 19 digits with a card prefix that pass the Luhn check. Ids that webhooks carry all the time hold such digits by chance. Measured over 200,000 to 600,000 random values each:

| Value | Flagged by the first detector |
| --- | --- |
| 40-character commit hash | 1 in 1,357 |
| Push event with 20 commit hashes | 1 in 72 |
| GUID with hyphens | 1 in 1,014 |
| Random latitude, as a JSON number | 1 in 35 |
| 13-digit id starting with 5 | 1 in 20 |

## Decision

Jeff chose these rules on December 29, 2026. They narrow the prefix and Luhn checks, which don't change.

1. **Hashes.** Digits inside a hex token are ignored. A hex token is a run of 24 or more hex digits, at least three of them letters, with no letter or digit on either side.
2. **GUIDs.** Digits inside a hyphenated GUID (8-4-4-4-12 hex digits, at least one of them a letter, with no letter or digit on either side) are ignored.
3. **Lengths.** The digit count must be one that the network issues. The table is in `tests/fixtures/card-numbers/README.md`.
4. **JSON numbers.** Only the integer part is scanned. The fraction and the exponent are ignored.

Digits that touch letters are still checked, so `visa4242424242424242` and card-swipe data are still refused. Rule 1 needs three letters because chip track 2 data is a card number, the letter `D`, more digits, and sometimes a closing `F`.

Rejected:

- **Ignoring any digits that touch a letter.** It is simpler and removes most of the same false alarms, but it misses card-swipe data, `visa4242...`, and a card number after an encoded colon (`%3A`) or a nested `\n`. It also does nothing for decimals.
- **Keeping the first rules and relying on `CardDetectionExcludedPaths`.** The operator would have to list every field that holds a hash or a GUID, for every source, after losing an event to each one.

## Status

Accepted (Jeff's decision, December 29, 2026). Adds to [ADR 0006](0006-envelope-and-erasure-index.md), section 3, which still says what happens on a match.

## Consequences

The check still misses some card numbers:

- A card number inside a 24-character or longer hex token, or written in the shape of a GUID, is stored.
- A card number in a form-encoded body with spaces, such as a Slack slash command, is stored, because the spaces arrive as `+` or `%20`. The first detector missed these too. A later card covers them.
- A card number written as a JSON number in scientific notation, such as `4.242424242424242e15`, is stored.

The check still raises some false alarms:

- Some long numeric ids are refused, because a 16-digit id can be a valid card number. For random ids, that is about 1 in 33 at 16 digits, and 1 in 10 for a 13-digit id that starts with 4. `CardDetectionExcludedPaths` is the way out for a known field.
- A decimal in a JSON string, or in a body that is not JSON, is scanned as text, so its fraction can still match.
