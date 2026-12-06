# Adaptive Grid (Top 50 USDT): research and design

**Bot:** `adaptive-grid-usdt` · **Code:** `Application/Trading/Strategies/AdaptiveGridStrategy.cs` · **Paper trading only.**
**Research run:** 3 Dec 2026. Harness, result tables and the data download script are in
`Desktop/mark document/Crypto Algo Research/Adaptive Grid/`.

## Answer

- **The current grid** (10 levels, 1% apart, fixed anchor, BTC):
  - Over 3 years it made **+34%**, while BTC buy & hold made **+80%**.
  - On the 10 largest coins it averaged **+7%**, ranging from −51% on AVAX to +41% on XRP.
  - In the held-out bear window (Jul 2025 → Nov 2026) it lost **−27% to −32%**, the same as simply holding.
  - Every sale wins. The losses are the unsold lots, which ride the market down.
- **The new adaptive grid (AG-1)** trades the 50 most liquid USDT pairs on 15-minute candles:
  - **3 years:** **+81%**, the same as BTC, with a **36%** worst drop vs **53%** for BTC (Sharpe 0.93 vs 0.66).
  - **Held-out window:** **−8%** vs BTC **−28%** and the current grid **−27% to −32%**.
  - **What it is:** "keep up in bull markets, lose much less in bear markets".
  - **What it isn't:** it **does not make money in a falling market**. The held-out profit factor was 0.94.
  - **Start-date sensitivity:** started in Dec 2024, it lost 31% over 2 years.
- **The first design** (A0, fixed before any test) lost **67%**. The trend and inventory controls that fixed it are described below.
- **Next step:** run AG-1 next to the current grid on live prices for 2–3 months before trusting it.

## Data and method

- **Data:** Binance spot 15m candles from **15 Dec 2023 to 1 Dec 2026**.
  - 92 coins: today's leaders, plus coins that were large earlier, including ones later delisted or migrated (MATIC, FTM, EOS).
  - The daily "top 50" is picked **point-in-time** from trailing 7-day volume, so it only uses what was known on the day.
- **Market periods:**
  - **2024:** bull. BTC +120%.
  - **2025:** chop. BTC −5%; the 92-coin basket −41%.
  - **2026 to date:** bear. BTC −12%.
- **Costs:** **0.10% fee + 0.05% slippage per side**. Each bot starts with $1,000.
- **No same-candle round trips.** Within a candle the order of high and low is unknown, so a lot is never bought and sold in the same candle. This understates grid profits.
- **Exact production code.** The backtest runs the app's own `AdaptiveGridStrategy`, `GridStrategy` and `PaperAccount` classes. The production default reproduces AG-1's result to the cent.
- **Protocol:**
  1. Design A0 up front.
  2. Diagnose it, then tune only on the **training window**, 15 Dec 2023 → 30 Jun 2025.
  3. Commit the rules (AG-1).
  4. Run once on the **held-out window**, 1 Jul 2025 → 1 Dec 2026.

## Results

### Held-out window (rules fixed before this run)

| | Return | Max DD | Sharpe | Trades | Avg invested |
|---|---:|---:|---:|---:|---:|
| **AG-1** | **−8.2%** | **29.0%** | −0.22 | 1,479 | 14% |
| A0 (pre-registered) | −58.2% | 71.0% | −1.33 | 11,474 | 47% |
| Current grid · BTC | −27.5% | 47.1% | −0.45 | 110 | 83% |
| Current grid · ETH | −31.6% | 55.8% | −0.43 | 295 | 68% |
| Current grid · SOL | −32.4% | 57.8% | −0.44 | 384 | 59% |
| BTC buy & hold | −27.7% | 53.0% | −0.34 | – | 100% |
| Equal-weight 10 majors | −33.4% | 68.3% | −0.20 | – | 100% |

### Full 3 years

| | Return | CAGR | Max DD | Sharpe | 2024 | 2025 | 2026 | Win % | PF | Fees |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| **AG-1** | **+80.6%** | 22.1% | **35.7%** | **0.93** | +101.4% | −7.7% | −13.5% | 66% | 1.13 | $485 |
| A0 | −67.1% | −31.3% | 78.3% | −0.59 | −24.4% | −48.7% | −16.2% | 83% | 0.88 | $776 |
| Current grid · BTC | +34.2% | 10.4% | 29.8% | 0.52 | +36.8% | +3.5% | −6.3% | 100% | – | $289 |
| Current grid · 10 majors avg | +6.9% | – | 43.7% | – | – | – | – | 100% | – | – |
| BTC buy & hold | +80.3% | 22.0% | 53.0% | 0.66 | +119.7% | −4.8% | −12.2% | | | |
| Equal-weight all 92 coins | +31.5% | 9.7% | 74.1% | 0.49 | +62.6% | −41.1% | +23.4% | | | |

### Robustness of AG-1 (full period)

| Test | Return | Max DD |
|---|---:|---:|
| Cost 0.20% per side | +65.5% | 37.6% |
| Cost 0.30% per side | +39.0% | 41.1% |
| Start +60 / +120 / +240 days | +66.2% / +16.9% / +16.9% | ~36% |
| **Start +360 days** (Dec 2024 → Dec 2026) | **−31.4%** | 33.5% |
| 3 levels instead of 5 | +72.9% | 37.0% |
| Universe 25 instead of 50 | +86.9% | 22.6% |
| No BTC market-regime filter | +40.7% | 51.4% |

The universe-25 result looks better, but it was seen after the held-out run. Treat it as a candidate for forward testing, not as a reason to switch.

## How we got from A0 to AG-1

1. **Why A0 failed (diagnosis):**
   - **Range-break stops:** 3,611 lots exited this way, losing **$5,297** combined.
   - **Take-profits:** 17,539 sales earned **$4,640**.
   - **The trap:** cutting broken ranges locked in losses before rebounds (−24% in the 2024 bull). Not cutting got stuck 80% invested through the 2025 alt decline (−58%). This is the same trap the earlier research found for the 1% grid.
   - **Why tweaks didn't help:** none of the 11 one-change variants made A0 profitable (−48% to −75%).
2. **Round 2 (training window only)** attacked the cause, which was holding inventory in falling coins:
   - a listing-age filter
   - no buys when BTC is risk-off
   - a trend gate
   - an exit when the trend breaks, replacing the distance stop
   - a relative-strength filter
   
   Together these took the result from −60% to −25%. **Widening spacing to 1× ATR** turned it positive (+42%).
3. **Round 3 (training window), one change at a time around that:**
   - **Spacing:** 1.5×–3× ATR forms a **smooth plateau** (+93% to +101%, Sharpe 1.55–1.71). 2× was chosen as its middle.
   - **Every filter earns its place.** Removing the trend gate cuts the result to +11%; removing relative strength cuts it to +20%. Going back to the range-break exit gives −4%.

**Why wide spacing is the key:** at 2× the 4h ATR (capped at 5%) the grid only trades real swings.
- Each round trip earns several times the 0.3% round-trip cost.
- There are ~4.5k trades in 3 years instead of 21k.
- Fees fall from $776 to $485 while profit per trip rises.

This matches the literature:
- Chen et al. 2025 ("Dynamic Grid Trading", arXiv:2506.11921) show a fixed grid has zero expected value on a random walk, and that resetting the grid when price leaves it is what adds value.
- Intraday crypto returns show reversal at 1–4h horizons (De Nicola, Ledger), and the grid harvests that in ranges.
- The inventory risk is what has to be managed, which is the same idea as the inventory skew in market-making models (Guéant–Lehalle–Fernandez-Tapia).

## AG-1 rules

| Part | Rule |
|---|---|
| Universe | Daily at 00:00 UTC: top **50** USDT spot pairs by trailing 7-day volume. Requirements: ≥ $5M/day volume, listed ≥ **180 days**, daily volatility ≥ 1% (no stable-like coins). Excluded: stablecoins, wrapped / gold tokens and tokenized stocks (Binance pairs that trade only against USDT). The engine streams the top 65 by 24h volume, refreshed daily. |
| Bars | 15-minute candles, processed as they close, all day. Regime bars (4h) are built from them. |
| Grid | **5 levels** below an anchor, spaced **2 × ATR(14, 4h)**, clamped to 0.8–5%. |
| Anchor | Re-centred on price while flat. Ratchets up when price closes above the grid, even with lots open: in a rally the grid follows. |
| Take-profit | Each lot sells **1 level up**, or **2 levels** if bought while the pair was trending up. |
| Buy filters | Pair above a **rising 4h EMA50**. Pair not lagging BTC by more than **10% over 30 days**. **BTC above its 100-day average.** Breaker off. No cooldown. |
| Trend exit | A 4h close below **EMA50 − 1 × ATR** sells all of the pair's lots and starts a **48h** cooldown. |
| Sizing and risk | **2%** of equity per lot. Max **10%** of equity per pair and **80%** invested in total. Equity **−15%** from its 30-day peak pauses buying for 3 days. |
| Regime labels | Kaufman efficiency ratio over 30 × 4h bars: < 0.30 is a range; otherwise up or down by EMA and direction. Shown per pair in the agent API. |

**In practice** it is invested only **~17%** of the time, mostly in bull phases. The rest sits in USDT, and that idle cash is part of why it loses little in bear markets.

## Live setup

- **Engine changes:**
  - `IDynamicUniverseStrategy` lets a bot's pairs change.
  - The engine resolves the top-65 pool and the listing dates at startup and every 24h, then re-subscribes the WebSocket and warms up new pairs.
  - Pairs still held are always kept in the pool.
  - `Candle.QuoteVolume` was added (Binance `q` field).
- **Memory:** about 65 streams × ~15 KB of rolling state. Warm-up is 1,000 × 15m candles per pair plus 1,000 BTC daily candles.
- **Paper account:** PaperAccount fee is `PaperTrading__FeeRate` (default 0.1%), with no slippage. Live P/L will therefore look a little better than the backtest's 0.15% per side.

## Read-only Claude Code access

Set `Agent__ApiKey` to a random value of at least 32 characters (`openssl rand -hex 32`) in `deploy/api.env`, then restart the API. Then:

```
claude mcp add --transport http alertme-bots https://<api-host>/mcp --header "Authorization: Bearer <key>"
```

**Tools:**

| Tool | What it returns |
|---|---|
| `list_bots` | Every bot's headline numbers |
| `get_bot` | One bot in detail |
| `get_strategy_state` | Per-pair regime, spacing, anchor and lots, plus market regime, breaker and settings |
| `get_positions` | Open positions |
| `get_trades` | Recent trades |
| `get_performance` | Realised P/L by exit reason and by pair |

The same data is at `GET /api/agent/bots[/{id}[/state|/positions|/trades|/performance]]`, using an `Authorization: Bearer` or `X-Agent-Key` header.

**Safety:** there are no write operations. Parameter changes are made in code by you. With no key set, the endpoints return 404.

## Limits

- **Survivorship:** the 92-coin pool still favours coins that exist today. Mid-caps that died without ever being large are missing.
- **Fills:** a fill is assumed at the level price (or the open on a gap) plus 0.05% slippage. There is no order-book depth or queue position, so small-cap pairs will fill worse in fast moves.
- **History length:** three years is one bull, one chop year and one bear. The tuning rounds looked at the training window many times; only the held-out window is clean.
- **Not proven:** that it makes money in a bear market. The live forward test is the real test.
