# Feature Status Report

| Feature | Status | Notes |
|---------|--------|-------|
| Authentication | Existing | Google OAuth and JWT Tokens implemented in AuthApiController |
| Authorization | Existing | Role-based (User / Admin) |
| Portfolio | Existing | Multi-portfolio support for Stocks/Crypto, PDF Sync |
| Watchlist | Existing | Watchlist items per user |
| CSE market data | Existing | StockService integration |
| CSE dividend ingestion | Existing | `CseDividendJob` fetches announcements and upserts `Dividends` |
| Dividend API | Existing | `GET /api/dividends/symbol/{symbol}` returns dividend history per stock |
| Stock detail dividend panel | Existing | Dashboard stock detail view renders dividend snapshot and table |
| Dividend payment date in news | Existing | News endpoints include `dividendPaymentDate`; CSE news prioritizes payment-date items |
| Binance WebSocket | Existing | BinanceService integration |
| Alerts | Existing | Alert configuration and background processing (`AlertJob.cs`) |
| Smarter alerts on holdings | New | `HoldingAlertJob` notifies on daily moves, volume spikes, 52-week highs/lows, new dividends and news for held securities; switches at `GET/PUT /api/holding-alerts/settings`, history at `GET /api/holding-alerts/events` |
| Daily portfolio briefing | New | `DailyBriefingJob` sends each user's morning summary (net worth, biggest moves, dividends coming, news on holdings) by Telegram and push at their Colombo time; `GET/PUT /api/briefing/settings`, `GET /api/briefing/preview`, `POST /api/briefing/send-test` |
| Saved stock screens | New | Filter every CSE stock on price, P/E, P/BV, dividend yield, ROE, debt/equity, market cap, turnover and distance from the 52-week high (`/api/screens`); `StockScreenJob` alerts after each trading day when a stock newly matches a saved screen |
| Yearly income report | New | `GET /api/reports/income?year=&basis=tax|calendar&format=json|csv`: estimated CSE dividends with withholding tax, realized gains and losses, and fees, per currency; CSV download |
| CSE recommendations | New | `RecommendationJob` makes short-term trade picks, 3–5 year dividend holds and holding reviews after each session, saves them, grades them after fees against the ASPI, and alerts on saved picks; nothing is traded (`/api/recommendations`, Docs/recommendations.md) |
| Crypto recommendations | New | `CryptoRecommendationJob` makes daily trade picks for every liquid Binance USDT coin (buy, target, stop-loss, gain after fees), saves them, grades them against Bitcoin, and alerts on saved picks from live prices; nothing is traded (`/api/crypto-recommendations`, Docs/crypto-recommendations.md) |
| Telegram | Existing | TelegramService sends alerts |
| Trading strategies | Existing | EMA/RSI logic implemented in `TradingBotService` / `EmaRsiStrategy` |
| Historical data | Missing / Partial | No extensive historical charting backend endpoints identified |
| Backtesting | Existing | `POST /api/backtests/run` replays a strategy (the live bots' classes and paper account) over past Binance candles or stored CSE daily prices and compares it with buy and hold; `GET /api/backtests/strategies` lists what can be run |
| Dashboard | Existing | React SPA frontend provides modern dashboard |
| Logging | Existing | Serilog implemented |
| Background services | Existing | `AlertJob.cs` evaluates alerts in the background |
