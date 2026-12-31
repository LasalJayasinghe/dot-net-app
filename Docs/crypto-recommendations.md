# Crypto recommendations

Suggests crypto trades for **every liquid coin on Binance spot** (pairs quoted in USDT), not just Bitcoin.
Each pick has a buy price, a target sell price, a stop-loss and the gain or loss at each after costs. Every
pick is saved and graded later against real daily candles, after costs and against simply holding Bitcoin.
**Nothing is ever traded**, on paper or for real: picks are a decision aid from past data, not financial
advice. Same idea as the CSE picks (`Docs/recommendations.md`), built for crypto.

## When it runs

`CryptoRecommendationJob` wakes every 5 minutes:

- **Alerts:** it checks the live Binance price of every open pick and alerts (push + Telegram, to users
  with holding alerts on) when a pick reaches its buy price, its target or its stop. Each pick alerts once
  per kind.
- **Daily run:** shortly after Binance's daily candle closes (00:00 UTC, 05:30 in Sri Lanka; it waits
  `RunAfterUtcMinutes`), it grades the saved picks and then makes new ones, once per day.

No price history is stored for crypto: each run downloads the last 200 daily candles of each coin from
Binance's public API (no keys), a few requests at a time.

## Which coins

1. Every Binance spot pair quoted in USDT that is trading.
2. Left out: stablecoins, fiat, wrapped and gold tokens (`ExcludeBases`), leveraged tokens (…UP/…DOWN), and
   tokens that trade only against USDT (on Binance those are tokenized equities and pegged tokens).
3. **Liquidity floor:** median daily traded value over the last 30 days of at least **$5 million**
   (`MinMedianQuoteVolume`). Coins far under it today are skipped before downloading.
4. At least 120 days of history (`MinHistoryDays`): new listings tend to bleed.

## Rules (`Application/Services/Recommendations/Crypto/CryptoRecommendationRules.cs`)

1. **Score (0–100):** trend (above the 50- and 100-day averages, 20 above 50, 30-day return against
   Bitcoin, RSI between 45 and 65) + momentum (this week's trading against the 30-day average, a 30-day
   rise that isn't a blow-off) + risk (calmer daily range and busier trading score higher). Each pick saves
   its reasons with their values.
2. **Filters:** score at least 60, above the 50-day average, RSI at most 72, and no one-day move over 35%
   in the last 14 days (pump or crash).
3. **Prices:** buy near support (the 20-day low or close − 1 ATR, half an ATR lower when Bitcoin is below its
   50-day average); stop 2 ATR below, capped at 15%; target at the 60-day high but at most 3 × the risk. The
   target must be at least 2 × the risk and give at least 5% after costs. Prices are rounded down to the
   pair's price step from Binance.
4. **Costs:** 0.1% Binance fee + 0.05% slippage on each side (`FeePercentPerSide`, `SlippagePercentPerSide`).
5. **How many:** up to 5 new picks a day (half when Bitcoin is weak), at most 20 open at once, one open pick
   per coin. Best scores first.

## Grading (`CryptoRecommendationGrader.cs`)

- A pick waits for its buy price for 7 days (then **Missed**), is **Entered** at the buy price (or the
  open, if it opened below), then closes at the **target**, the **stop** (the open if it gapped through) or
  after 30 days at the daily close (**Expired**). A day that touches both stop and target counts as the stop.
- Returns are after costs on both sides. Bitcoin's move over the same days is saved beside it; a pick
  counts as good only if it beat holding Bitcoin. Bitcoin's own picks are graded on return only.

## Settings

All in the `CryptoRecommendations` config section (`CryptoRecommendationOptions.cs`), e.g. the environment
variable `CryptoRecommendations__MinMedianQuoteVolume=10000000`. Main ones and their defaults:

| Setting | Default |
|---|---|
| `MinMedianQuoteVolume` | 5,000,000 (USDT a day) |
| `MinHistoryDays` | 120 |
| `MaxPicksPerDay` / `MaxOpenPicks` | 5 / 20 |
| `MinScore` | 60 |
| `MinNetGainPercent` | 5 |
| `MaxStopPercent` | 15 |
| `FeePercentPerSide` / `SlippagePercentPerSide` | 0.1 / 0.05 |
| `BuyWithinDays` / `MaxHoldDays` | 7 / 30 |
| `MaxCoinsScanned` | 400 |
| `RuleVersion` | c1 (change it when you change a rule, so results stay apart) |

## API

| Endpoint | Description |
|---|---|
| `GET /api/crypto-recommendations?status=open\|closed\|all` | Saved picks; open ones carry the live price and return so far |
| `GET /api/crypto-recommendations/scoreboard` | Closed picks overall, by result, confidence and signal: count, beat Bitcoin, profitable, average returns |
| `GET /api/crypto-recommendations/settings` | Settings in use |
| `POST /api/admin/crypto-recommendations/run?force=` | Admin: run for the newest closed day now |
| `GET /api/admin/crypto-recommendations/runs` | Admin: recent runs and notes |
