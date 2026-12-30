# CSE recommendations

Suggests Colombo Stock Exchange buys and sells, saves every suggestion, and grades it later against real
prices, after fees and against the ASPI. **Nothing is ever traded**, on paper or for real: picks are a
decision aid from past data, not financial advice.

## What it makes

After each session closes (once `CseHistoryJob` has recorded the closing prices), `RecommendationJob`
grades the saved picks and then makes new ones:

| Kind | What | Prices |
|---|---|---|
| **Trade** | Short-term, days to a few weeks | buy price, target, stop-loss, buy-by date |
| **LongTermHold** | 3 to 5 years, only for strong, steady dividend payers | buy price, fair-value target (or none: held for the dividends), stop-loss on weekly closes |
| **HoldingReview** | Hold, Add, Trim or Sell for every user's CSE holdings | target above the user's break-even price, stop-loss |

While the market is open the job alerts (push + Telegram, to users with holding alerts on) when a saved
pick reaches its buy price, its target or its stop. Each pick alerts once per kind.

## Rules (`Application/Services/Recommendations/RecommendationRules.cs`)

1. **Liquidity filter:** over the last 60 sessions the stock traded on at least 80% of days and its median
   daily turnover is at least LKR 2 million. The suggested position stays under 5% of average turnover.
2. **Score (0–100):** value (P/E and P/BV against the market's from `CseMarketDaily`, dividend yield, ROE,
   debt; only Verified or Manual report figures) + trend (50-day average, 20/50 cross, 3-month return
   against the ASPI, RSI) + risk (daily range, turnover). Each pick saves its reasons with their values.
3. **Trade prices:** buy near support (recent 20-day low or close − 1 ATR, lower when the ASPI is below its
   50-day average); stop 2 ATR below, capped at 10%; target at resistance or fair value, at most 3 × the
   risk. The target must be at least 2 × the risk and give at least 3% after the 1.12% fee on each side.
4. **Long-term hold:** dividend yield ≥ the market's and ≥ 6%; dividends in each of the last 3 years with no
   cut; dividend ≤ trailing EPS; debt/equity ≤ 1.5; P/E and P/BV ≤ 1.5 × the market's. Stop 20% below,
   checked on weekly closes; a later dividend cut closes the hold.
5. **Sector cap:** at most 2 open picks per sector, once sectors are set.
6. **Possible corporate actions:** prices aren't adjusted for splits, bonus or rights issues, so a stock with
   a one-day move over 35% in the window gets no pick (reviews say to check it).

## Grading (`RecommendationGrader.cs`)

- A pick waits for its buy price until its buy-by date (then **Missed**), is **Entered** at the buy price
  (or the open, if it opened below), then closes at the **target**, the **stop** (the open if it gapped
  through) or after the longest holding time (**Expired**). A day that touches both stop and target counts
  as the stop.
- Returns are after the 1.12% fee on each side, plus dividends after 15% tax while held. The ASPI's move
  over the same days is saved beside it; holds are also compared with the market's dividend yield. A pick
  counts as good only if it beat the ASPI.
- Holding reviews are graded after 20 sessions: Hold/Add were right if the stock beat the ASPI, Trim/Sell
  if it didn't.

## Settings

All in the `Recommendations` config section (`RecommendationOptions.cs`), e.g. the environment variable
`Recommendations__MinDividendYieldPercent=7`. Main ones and their defaults:

| Setting | Default |
|---|---|
| `MinDividendYieldPercent` | 6 |
| `MaxTradePicksPerDay` / `MaxLongTermPicksPerDay` | 5 / 3 |
| `MinMedianTurnoverLkr` | 2,000,000 |
| `MinNetGainPercent` | 3 |
| `MaxStopTradePercent` / `MaxStopHoldPercent` | 10 / 20 |
| `MaxOpenPicksPerSector` | 2 |
| `PriceStep` | 0.10 (check against CSE's current price-step rules) |
| `RuleVersion` | v1 (change it when you change a rule, so results stay apart) |

## API

| Endpoint | Description |
|---|---|
| `GET /api/recommendations?kind=trade\|hold\|all&status=open\|closed\|all` | Saved picks with the latest price and return so far |
| `GET /api/recommendations/holdings` | The user's latest holding reviews |
| `GET /api/recommendations/scoreboard` | Closed picks by kind, confidence, signal and verdict: count, beat the ASPI, profitable, average returns |
| `GET /api/recommendations/settings` | Settings in use |
| `POST /api/admin/recommendations/run?force=` | Admin: run for the latest session now |
| `GET /api/admin/recommendations/runs` | Admin: recent runs and notes |
| `PUT /api/admin/recommendations/sectors` | Admin: `{"JKH": "Diversified Holdings"}` |

## Data notes

- `CsePriceDaily` holds about 13 months, so the rules use 20/50-day windows, not 200.
- Long-term holds need 3 years of dividends. `CseDividendJob` now backfills past announcements on start
  (a month at a time, up to 4 years, no news articles). Until the history reaches back far enough, the run
  notes say so and no long-term holds are made.
- No sector source is wired up; sectors are set by an admin.
