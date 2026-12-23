# Volatility Swing BTC: design

**Bot:** `volatility-swing-btc` · **Code:** `Application/Trading/Strategies/VolatilitySwingStrategy.cs` · **Paper trading only.**
**Status:** in the backtest catalog only (not a live paper bot yet). Not yet backtested on real Binance history.

## Why

`grid-btc` gets stuck after a drop: its anchor only moves up, so all 10 levels fill and wait for a recovery,
with no stop. This bot keeps the "buy dips, sell the bounce" idea but:

- aims for **2–3% per trade** instead of ~1%, so fees (≈0.3% round trip) take a small share;
- **resets buy prices that go stale**, so a buy level from before a move never sits stranded;
- has a **stop-loss**, a **time limit**, and a **trend pause** so it doesn't buy into a falling market.

## Rules (defaults, agreed 23 Dec 2026)

| Rule | Default |
|---|---|
| Coin | BTCUSDT (`Symbol` setting) |
| Bars | 15m; 1h and 4h bars built from them |
| Swing | 1.5 × ATR(14, 4h) / price, kept between **2% and 3%** |
| Buy, lot 1 | one swing under the 1h EMA(20) |
| Buy, lot 2 | one swing under lot 1 (at most **2 lots**, **25% of equity** each) |
| Take profit | each lot sells **+1 swing** above its buy price (the swing when it was bought) |
| Stale buy reset | an unfilled buy price expires after **48h** and is set again from current prices |
| Stop-loss | price **5% below the lowest lot** → sell everything |
| Time limit | a lot older than **5 days** sells as soon as it covers both fees (+0.1%) |
| Trend pause | no buying while price is below a **falling 4h EMA(50)** |
| After a stop | wait **12h**; buy price is at most the stop price − 1 × 1h ATR; buys only after an hour closes higher than the one before |

Break-even maths: with a 2–3% target, ~0.3% round-trip cost and a stop about 5–7% below the entry, the bot
needs to win roughly **70%** of trades to break even (vs ~85% for a 1% target).

## How to test

Backtest it from the app (Backtests → "Volatility Swing BTC") or `POST /api/backtests/run` with
`strategyId = volatility-swing-btc`. Suggested protocol, as for the adaptive grid:

1. Compare with `grid-btc` and BTC buy-and-hold on 15m bars over the longest range allowed (~4 years).
2. Look at bull (2024), chop (2025) and bear (2026) periods separately.
3. Keep the last year out of any tuning; the pass mark is beating buy-and-hold after fees on that held-out year.
