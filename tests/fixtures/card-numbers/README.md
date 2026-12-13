# Card-number test fixtures

Test card numbers for the card-number detector (card M3-04). Every number here is a published test number. None is a real card.

## Source of the test numbers

[Stripe testing cards](https://docs.stripe.com/testing#cards), "Simulate a payment by card brand" table, read December 13, 2026.

| Brand | Number | In the card's ranges |
| --- | --- | --- |
| Visa | 4242424242424242 | Yes (4) |
| Visa (debit) | 4000056655665556 | Yes (4) |
| Mastercard | 5555555555554444 | Yes (51-55) |
| Mastercard (2-series) | 2223003122003222 | Yes (2221-2720) |
| Mastercard (debit) | 5200828282828210 | Yes (51-55) |
| Mastercard (prepaid) | 5105105105105100 | Yes (51-55) |
| American Express | 378282246310005 | Yes (37) |
| American Express | 371449635398431 | Yes (37) |
| Discover | 6011111111111117 | Yes (6011) |
| Discover | 6011000990139424 | Yes (6011) |
| Discover (debit) | 6011981111111113 | Yes (6011) |
| Diners Club | 3056930009020004 | **No** (30) |
| Diners Club (14-digit card) | 36227206271667 | **No** (36) |
| BCcard and DinaCard | 6555900000604105 | Yes (65) |
| JCB | 3566002020360505 | **No** (3528-3589) |
| UnionPay | 6200000000000005 | **No** (62) |
| UnionPay (debit) | 6200000000000047 | **No** (62) |
| UnionPay (19-digit card) | 6205500000000000004 | **No** (62) |

## Card ranges

The card names Visa 4, Mastercard 51-55 and 2221-2720, American Express 34 and 37, and Discover 6011, 644-649, and 65.

Published source: [Wikipedia, Payment card number, IIN ranges](https://en.wikipedia.org/wiki/Payment_card_number), read December 13, 2026. It matches the card for those four brands, with one addition and three more networks:

| Network | Published IIN ranges | Lengths |
| --- | --- | --- |
| Visa | 4 | 13, 16, 19 |
| Mastercard | 2221-2720, 51-55 | 16 |
| American Express | 34, 37 | 15 |
| Discover | 6011, 644-649, 65, and 622126-622925 (UnionPay co-branded) | 16-19 |
| Diners Club International | 30, 36, 38, 39 | 14-19 |
| JCB | 3528-3589 | 16-19 |
| UnionPay | 62 | 16-19 |

The final range list is blocked on Jeff's decision; see the pull request's `## Blocked` section.
