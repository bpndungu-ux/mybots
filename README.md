# mybots

## TrendScalperCBot

A cTrader cBot for trend-following scalping: takes frequent, small, high-probability
trades in the direction of the prevailing short-term trend.

**Strategy**
- **Direction**: EMA(9)/EMA(21) crossover on the chart's timeframe (intended for M1/M5).
- **Trend filter**: ADX(14) must be above a threshold (default 20) before a crossover is
  taken as a signal, to avoid trading false crosses in a flat/choppy market.
- **Spread filter**: skips entries when the current spread exceeds a max pip threshold,
  since scalping profit margins are easily eaten by wide spreads.
- **Risk management**: position size is calculated from a fixed % of account balance risked
  per trade, combined with a fixed pip stop loss. Take profit is a fixed pip target.
- **Trend-reversal exit**: if enabled (default on), an opposite EMA crossover while a
  position is open closes it immediately rather than waiting for the stop or target -
  keeps losers small and locks in gains faster when the trend flips.

Only one position is held at a time.

### Parameters

| Group | Parameter | Default | Description |
|---|---|---|---|
| Trend | Fast EMA Period | 9 | Fast EMA length |
| Trend | Slow EMA Period | 21 | Slow EMA length |
| Trend | ADX Period | 14 | ADX smoothing period |
| Trend | ADX Threshold | 20 | Minimum ADX value to allow entries |
| Risk | Stop Loss (pips) | 10 | Fixed stop distance |
| Risk | Take Profit (pips) | 15 | Fixed target distance |
| Risk | Risk Per Trade (%) | 1.0 | % of account balance risked per trade, used to size volume |
| Risk | Max Spread (pips) | 2.0 | Entries are skipped above this spread |
| Risk | Exit On Trend Reversal | true | Close open position on an opposite crossover |
| General | Label | TrendScalper | Order/position label used by the bot |

### Installing in cTrader

1. Open **cTrader Desktop** > **Automate**.
2. Click **Add** > **New cBot**, give it a name (e.g. `TrendScalperCBot`), and open the code editor.
3. Replace the generated boilerplate with the contents of [`src/TrendScalperCBot.cs`](src/TrendScalperCBot.cs).
4. Build (it will compile against the `cAlgo.API` assembly already provided by cTrader).
5. Backtest it: **Automate** > select the cBot > **Backtesting** tab, choose a symbol (e.g.
   EURUSD), timeframe (M1 or M5), date range, and run. Use the **Optimization** tab to sweep
   EMA/ADX/SL/TP parameters.
6. Once you're happy with the backtest, run it live on a **demo account** first before risking
   real funds.

### Next steps to consider

- Walk-forward test across multiple periods/symbols before trusting any backtest.
- Add a trading-session filter (e.g. avoid low-liquidity hours) if backtests show poor
  performance outside major sessions.
- Consider an ATR-based stop/target instead of fixed pips if performance varies a lot by
  symbol/volatility regime.
- Add a max-daily-loss or max-trades-per-day guard for live risk control.
