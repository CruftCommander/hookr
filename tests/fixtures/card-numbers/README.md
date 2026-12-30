# Card-number test fixtures

Test card numbers for the card-number detector (card M3-04). Every number here is a published test number. None is a real card.

## Source of the test numbers

[Stripe testing cards](https://docs.stripe.com/testing#cards), "Simulate a payment by card brand" table, read December 13, 2026.

| Brand | Number | Prefix range |
| --- | --- | --- |
| Visa | 4242424242424242 | 4 |
| Visa (debit) | 4000056655665556 | 4 |
| Mastercard | 5555555555554444 | 51-55 |
| Mastercard (2-series) | 2223003122003222 | 2221-2720 |
| Mastercard (debit) | 5200828282828210 | 51-55 |
| Mastercard (prepaid) | 5105105105105100 | 51-55 |
| American Express | 378282246310005 | 37 |
| American Express | 371449635398431 | 37 |
| Discover | 6011111111111117 | 6011 |
| Discover | 6011000990139424 | 6011 |
| Discover (debit) | 6011981111111113 | 6011 |
| Diners Club | 3056930009020004 | 30 |
| Diners Club (14-digit card) | 36227206271667 | 36 |
| BCcard and DinaCard | 6555900000604105 | 65 |
| JCB | 3566002020360505 | 3528-3589 |
| UnionPay | 6200000000000005 | 62 |
| UnionPay (debit) | 6200000000000047 | 62 |
| UnionPay (19-digit card) | 6205500000000000004 | 62 |

The same section's co-branded table adds four more, all detected through their Visa or Mastercard prefix: 4000002500001001 and 4000050360000001 (Visa), 5555552500001001 and 5555050360000080 (Mastercard).

## Card ranges

`CardNumberDetector` flags a prefix from every network below, at the lengths that network issues. Card M3-04 named only the first four; Stripe also publishes Diners Club, JCB, and UnionPay test numbers, so Jeff chose to cover every published network (December 13, 2026).

Published source: [Wikipedia, Payment card number, IIN ranges](https://en.wikipedia.org/wiki/Payment_card_number), read December 13, 2026:

| Network | Published IIN ranges | Lengths |
| --- | --- | --- |
| Visa | 4 | 13, 16, 19 |
| Mastercard | 2221-2720, 51-55 | 16 |
| American Express | 34, 37 | 15 |
| Discover | 6011, 644-649, 65, and 622126-622925 (UnionPay co-branded) | 16-19 |
| Diners Club International | 30, 36, 38, 39 | 14-19 |
| JCB | 3528-3589 | 16-19 |
| UnionPay | 62 | 16-19 |

UnionPay's 62 also covers Discover's co-branded 622126-622925. Until card P-01, the detector ignored the Lengths column. [ADR 0007](../../../docs/adr/0007-card-number-detection.md) records the current rules.

## Synthetic negatives

The tests also use values that must not be flagged. They are synthetic, built to fail exactly one check:

| Number | Why it is not a card number |
| --- | --- |
| 4242424242424241 | Fails the Luhn check |
| 1234567890000007 | Passes Luhn; prefix 1 is no card network |
| 411100000008 | 12 digits |
| 41110000000000000008 | 20 digits |
| 5500000000004 | Passes Luhn; Mastercard issues no 13-digit number |
| 400000000000006 | Passes Luhn; Visa issues no 15-digit number |
| 6200000000000 | Passes Luhn; UnionPay issues no 13-digit number |

The hashes, GUIDs, and decimals in the tests are random values, found by sampling, that hold a digit run with a card prefix that passes Luhn. The other numbers in the length tests are a prefix from the table above, zeros, and a check digit.
