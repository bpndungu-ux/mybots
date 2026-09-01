using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    // =====================================================================================
    //  EqualWeightPortfolioBot
    // -------------------------------------------------------------------------------------
    //  An equal-weight, ALWAYS-LONG, buy-and-hold portfolio across many symbols.
    //
    //  There is deliberately NO entry signal and NO exit signal. The bot's whole job is:
    //    1. Hold a target notional weight in each symbol.
    //    2. Rebalance (top up) when a symbol drifts below target beyond a band.
    //    3. Never breach a gross-leverage cap, and defend the account with exposure-based
    //       risk controls (margin floors, drawdown kill-switch, spread guard).
    //    4. Measure what the strategy actually costs to carry (swap/financing), which the
    //       original backtest could not.
    //
    //  ---------------------------------------------------------------------------------
    //  ON STOP-LOSSES  (intentionally absent)
    //  ---------------------------------------------------------------------------------
    //  No per-position stop-losses are placed. This is a deliberate strategy choice, not
    //  an oversight. A stop converts buy-and-hold into a trend/exit strategy with a very
    //  different (and historically worse for a diversified long book) return profile: it
    //  realises losses at local troughs and forfeits the mean-reverting recovery that a
    //  hold-through would have captured. Risk here is managed by EXPOSURE, not by stops:
    //  the gross-leverage cap, the margin floors, and the equity-drawdown kill-switch
    //  below are the replacements for a stop. If you ever want stops back, that is a
    //  different strategy — add them explicitly, don't bolt them on.
    //
    //  ---------------------------------------------------------------------------------
    //  ON SELLING  (rebalance is BUY-ONLY)
    //  ---------------------------------------------------------------------------------
    //  You specified that the pro-rata margin reduction is "the only circumstance in which
    //  the bot sells." I have honoured that literally: routine rebalancing NEVER trims an
    //  overweight symbol. It only tops UP symbols that have drifted BELOW target beyond the
    //  drift band. Winners are left to run (they are capped by the gross-leverage check,
    //  which simply refuses to add more, not by selling). The only code paths that reduce
    //  a position are (a) the margin HardFloor pro-rata cut and (b) the drawdown kill-switch
    //  flatten. If you actually want two-sided rebalancing (trim overweights too), that is a
    //  one-line change flagged in RebalanceSymbol() — but it contradicts the sentence above,
    //  so I left it off.
    //
    //  ---------------------------------------------------------------------------------
    //  ACCESS RIGHTS  (why FullAccess)
    //  ---------------------------------------------------------------------------------
    //  Writing the cost CSV requires file-system access. cTrader's AccessRights enum only
    //  offers None or FullAccess — there is no file-system-only tier — so this must be
    //  FullAccess. That removes the sandbox: the bot could touch any file the OS user can
    //  and open network sockets. This code confines itself to one log directory and makes
    //  no network calls; treat any future edit to this file with that privilege in mind.
    // =====================================================================================
    [Robot(AccessRights = AccessRights.FullAccess, TimeZone = TimeZones.UTC, AddIndicators = false)]
    public class EqualWeightPortfolioBot : Robot
    {
        public enum RebalanceSchedule
        {
            Daily,
            Weekly,
            Monthly
        }

        // ------------------------------------------------------------------ Universe
        [Parameter("Symbols (comma-separated)", DefaultValue =
            "XAUUSD,SpotCrude,NAS100,US500,US30,GER40,AUS200,EURGBP,EURAUD,EURCHF,AUDCAD,AUDNZD,GBPJPY")]
        public string SymbolsCsv { get; set; }

        // ------------------------------------------------------------------ Sizing
        // Fully invested at 1.0 (sum of target notionals == equity). >1.0 uses leverage.
        [Parameter("Target Gross Leverage", DefaultValue = 1.0, MinValue = 0.0, Step = 0.1)]
        public double TargetGrossLeverage { get; set; }

        // ------------------------------------------------------------------ Rebalancing
        [Parameter("Rebalance Schedule", DefaultValue = RebalanceSchedule.Monthly)]
        public RebalanceSchedule Schedule { get; set; }

        // A symbol is only traded when its live notional deviates from target by MORE than
        // this percentage. See RebalanceSymbol() for what the band is protecting against.
        [Parameter("Drift Band (%)", DefaultValue = 20.0, MinValue = 0.0, Step = 1.0)]
        public double DriftBandPercent { get; set; }

        // ------------------------------------------------------------------ Risk controls
        [Parameter("Max Gross Leverage", DefaultValue = 1.0, MinValue = 0.0, Step = 0.1)]
        public double MaxGrossLeverage { get; set; }

        [Parameter("Min Margin Level (%)", DefaultValue = 300.0, MinValue = 0.0)]
        public double MinMarginLevelPercent { get; set; }

        [Parameter("Hard Floor Margin Level (%)", DefaultValue = 150.0, MinValue = 0.0)]
        public double HardFloorMarginLevelPercent { get; set; }

        [Parameter("Max Drawdown from HWM (%)", DefaultValue = 25.0, MinValue = 0.0)]
        public double MaxDrawdownPercent { get; set; }

        // A rebalance trade is skipped in any symbol whose live spread exceeds this multiple
        // of that symbol's own trailing 20-sample median spread.
        [Parameter("Max Spread Multiple", DefaultValue = 3.0, MinValue = 1.0, Step = 0.5)]
        public double MaxSpreadMultiple { get; set; }

        // ------------------------------------------------------------------ Instrumentation
        [Parameter("CSV Log Hour (UTC)", DefaultValue = 22, MinValue = 0, MaxValue = 23)]
        public int CsvLogHour { get; set; }

        // Leave blank to default to <MyDocuments>/cAlgo/Data/EqualWeightPortfolioBot.
        [Parameter("Log Directory (blank = default)", DefaultValue = "")]
        public string LogDirectory { get; set; }

        // ------------------------------------------------------------------ Internals
        private const string BotLabel = "EqualWeightPortfolio";

        // Resolved, tradable universe. Symbols that fail to resolve are logged and dropped.
        private readonly List<Holding> _holdings = new List<Holding>();

        private DateTime _inception;
        private double _equityHighWaterMark;
        private bool _killSwitch;                 // drawdown breach -> no re-entry until restart

        // Daily bookkeeping guards (one action per calendar day).
        private DateTime _lastRebalanceDate = DateTime.MinValue;
        private DateTime _lastCsvDate = DateTime.MinValue;
        private DateTime _lastSpreadSampleDate = DateTime.MinValue;

        // Running average equity for the annualised-swap-cost figure.
        private double _equitySampleSum;
        private long _equitySampleCount;

        private string _csvPath;

        /// <summary>Per-symbol state: the resolved Symbol plus a rolling window of daily spread samples.</summary>
        private sealed class Holding
        {
            public Symbol Symbol;
            public string Name;
            public readonly List<double> DailySpreadSamples = new List<double>(); // price units, most-recent last

            public double MedianSpread()
            {
                if (DailySpreadSamples.Count == 0)
                    return double.NaN;
                var sorted = DailySpreadSamples.OrderBy(x => x).ToList();
                int mid = sorted.Count / 2;
                return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
            }
        }

        // =================================================================== Lifecycle
        protected override void OnStart()
        {
            _inception = Server.Time;
            _equityHighWaterMark = Account.Equity;

            ResolveSymbols();

            if (_holdings.Count == 0)
            {
                Print("[FATAL] No symbols resolved from '{0}'. Nothing to trade — stopping.", SymbolsCsv);
                Stop();
                return;
            }

            InitCsv();

            Print("[START] {0} live symbols: {1}", _holdings.Count,
                string.Join(", ", _holdings.Select(h => h.Name)));
            Print("[START] TargetGrossLev={0}  MaxGrossLev={1}  DriftBand={2}%  Schedule={3}",
                TargetGrossLeverage, MaxGrossLeverage, DriftBandPercent, Schedule);
            Print("[START] MinMarginLevel={0}%  HardFloor={1}%  MaxDrawdown={2}%  MaxSpreadMult={3}",
                MinMarginLevelPercent, HardFloorMarginLevelPercent, MaxDrawdownPercent, MaxSpreadMultiple);

            // Everything is time-driven, not chart-driven, so we don't depend on the chart's
            // timeframe. A one-minute heartbeat is ample for a monthly buy-and-hold book and
            // keeps the risk checks responsive.
            Timer.Start(TimeSpan.FromSeconds(60));

            // Seed one spread sample immediately so the guard has data on day one.
            SampleSpreads();
            // Run an initial rebalance so a freshly started bot reaches its target weights.
            RunRiskAndRebalanceCycle();
        }

        protected override void OnTimer()
        {
            RunRiskAndRebalanceCycle();

            // Daily instrumentation: sample spreads once per day, and write the cost CSV at
            // the configured hour.
            var today = Server.Time.Date;
            if (_lastSpreadSampleDate != today)
            {
                SampleSpreads();
                _lastSpreadSampleDate = today;
            }
            if (Server.Time.Hour == CsvLogHour && _lastCsvDate != today)
            {
                WriteCsvRow();
                _lastCsvDate = today;
            }
        }

        protected override void OnStop()
        {
            Print("[STOP] Bot stopped. Positions are left open (buy-and-hold). Killswitch={0}", _killSwitch);
        }

        // =================================================================== Symbol resolution
        // A cBot attaches to ONE chart symbol but trades all N. We resolve each name via
        // Symbols.GetSymbol and trade it through the symbol-name overload of ExecuteMarketOrder.
        // Anything that throws, returns null, or isn't offered by the broker is logged and
        // skipped — one bad name must never stop the bot from trading the rest.
        private void ResolveSymbols()
        {
            var names = (SymbolsCsv ?? string.Empty)
                .Split(new[] { ',', ';', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.Trim())
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var name in names)
            {
                Symbol sym = null;
                try
                {
                    sym = Symbols.GetSymbol(name);
                }
                catch (Exception ex)
                {
                    Print("[SKIP] Symbol '{0}' failed to resolve: {1}", name, ex.Message);
                    continue;
                }

                if (sym == null)
                {
                    Print("[SKIP] Symbol '{0}' not found in broker symbol list.", name);
                    continue;
                }

                _holdings.Add(new Holding { Symbol = sym, Name = sym.Name });
            }
        }

        // =================================================================== Risk + rebalance cycle
        //
        //  CHECK ORDER (global gates first, then per-symbol). Global gates that fail abort the
        //  whole cycle on purpose; per-symbol failures are isolated in try/catch so one bad
        //  symbol never aborts the loop.
        //
        //    0. Update equity high-water mark.
        //    1. DRAWDOWN kill-switch  -> if breached: flatten everything, latch killswitch, return.
        //    2. Killswitch latched    -> return (no re-entry until the bot is restarted).
        //    3. MARGIN hard floor      -> pro-rata reduce every position (the ONLY sell path
        //                                 besides the kill-switch). Then continue.
        //    4. MARGIN soft floor      -> set "no new exposure" flag for this cycle (still allowed
        //                                 to have reduced above; just can't ADD).
        //    5. Rebalance due?         -> if not on schedule, stop here.
        //    6. Per symbol (isolated):
        //         a. SPREAD guard      -> skip symbol if live spread > mult * median.
        //         b. DRIFT band        -> skip symbol if within band.
        //         c. size the top-up (buy-only), normalize DOWN, skip if < VolumeInUnitsMin.
        //         d. soft-floor flag   -> skip (can't add new exposure).
        //         e. GROSS cap         -> refuse if the add would breach MaxGrossLeverage.
        //         f. execute the buy.
        private void RunRiskAndRebalanceCycle()
        {
            if (Account.Equity > _equityHighWaterMark)
                _equityHighWaterMark = Account.Equity;

            // 1. Drawdown kill-switch.
            double ddPercent = _equityHighWaterMark <= 0
                ? 0
                : (_equityHighWaterMark - Account.Equity) / _equityHighWaterMark * 100.0;
            if (!_killSwitch && ddPercent >= MaxDrawdownPercent)
            {
                Print("[!!! DRAWDOWN BREACH !!!] Equity {0:F2} is {1:F2}% below HWM {2:F2} (limit {3}%). " +
                      "FLATTENING ALL POSITIONS and latching killswitch. Manual restart required to resume.",
                    Account.Equity, ddPercent, _equityHighWaterMark, MaxDrawdownPercent);
                FlattenAll();
                _killSwitch = true;
                return;
            }

            // 2. Killswitch latched -> do nothing further, ever, until restart.
            if (_killSwitch)
                return;

            // 3. Margin hard floor -> pro-rata reduction (a selling path).
            double? marginLevel = Account.MarginLevel; // null when no margin is used
            if (marginLevel.HasValue && marginLevel.Value < HardFloorMarginLevelPercent)
            {
                Print("[HARD FLOOR] MarginLevel {0:F1}% < HardFloor {1}%. Reducing all positions pro-rata.",
                    marginLevel.Value, HardFloorMarginLevelPercent);
                ReduceProRata(marginLevel.Value);
                return; // let margin settle; next cycle re-evaluates.
            }

            // 4. Margin soft floor -> allowed to hold, not to add.
            bool blockNewExposure = marginLevel.HasValue && marginLevel.Value < MinMarginLevelPercent;
            if (blockNewExposure)
                Print("[SOFT FLOOR] MarginLevel {0:F1}% < MinMarginLevel {1}%. Blocking NEW exposure this cycle.",
                    marginLevel.Value, MinMarginLevelPercent);

            // 5. Is a rebalance due on the schedule?
            if (!IsRebalanceDue())
                return;

            Print("[REBALANCE] {0} rebalance due at {1:u}. Equity={2:F2}",
                Schedule, Server.Time, Account.Equity);
            _lastRebalanceDate = Server.Time.Date;

            int n = _holdings.Count;
            double targetNotionalPerSymbol = Account.Equity * TargetGrossLeverage / n;

            foreach (var h in _holdings)
            {
                try
                {
                    RebalanceSymbol(h, targetNotionalPerSymbol, blockNewExposure);
                }
                catch (Exception ex)
                {
                    // One symbol blowing up must not abort the rest of the loop.
                    Print("[ERROR] {0}: rebalance failed, skipping. {1}", h.Name, ex.Message);
                }
            }
        }

        // ------------------------------------------------------------------ Per-symbol rebalance
        private void RebalanceSymbol(Holding h, double targetNotional, bool blockNewExposure)
        {
            var sym = h.Symbol;

            // (a) SPREAD GUARD. A blown-out spread means we'd pay a large, transient toll to
            //     trade. We defer rather than pay it — the position isn't going anywhere.
            double median = h.MedianSpread();
            if (!double.IsNaN(median) && median > 0 && sym.Spread > MaxSpreadMultiple * median)
            {
                Print("[SKIP spread] {0}: spread {1} > {2}x median {3}. Deferring.",
                    h.Name, sym.Spread, MaxSpreadMultiple, median);
                return;
            }

            double currentNotional = CurrentNotional(sym);

            // (b) DRIFT BAND.
            //     Why a band at all? Without it, every tiny deviation from target — caused by
            //     nothing more than price noise — would trigger a trade. Each trade pays the
            //     spread (and swap on the churned size), so continuously "correcting" a
            //     diversified book bleeds money for zero exposure benefit: you'd be buying and
            //     selling the same weight back and forth and handing the spread to the broker
            //     each round-trip. The band says "only act when drift is economically
            //     meaningful," turning a noisy, high-turnover process into a handful of trades
            //     a year. Wider band = less churn but looser tracking; narrower = tighter
            //     tracking but more cost. 20% is a sane default for a monthly book.
            double drift = targetNotional <= 0 ? 0 : Math.Abs(currentNotional - targetNotional) / targetNotional * 100.0;
            if (drift <= DriftBandPercent)
            {
                Print("[HOLD] {0}: notional {1:F2} vs target {2:F2} (drift {3:F1}% <= band {4}%). No trade.",
                    h.Name, currentNotional, targetNotional, drift, DriftBandPercent);
                return;
            }

            // (c) Size the correction. BUY-ONLY: we only add when UNDER target. If a symbol is
            //     OVER target we do nothing (see header: routine rebalance never sells).
            //     >>> To enable two-sided rebalancing, remove this guard and allow the negative
            //         branch to partial-close. That contradicts "the only circumstance the bot
            //         sells is the hard floor", so it is intentionally disabled. <<<
            if (currentNotional >= targetNotional)
            {
                Print("[HOLD] {0}: OVER target by drift {1:F1}% but rebalance is buy-only; leaving it to run.",
                    h.Name, drift);
                return;
            }

            double addNotional = targetNotional - currentNotional;
            double notionalPerUnit = NotionalPerUnit(sym);
            if (notionalPerUnit <= 0)
            {
                Print("[SKIP] {0}: could not price a unit (notional/unit <= 0). Skipping.", h.Name);
                return;
            }

            double rawVolume = addNotional / notionalPerUnit;
            double volume = sym.NormalizeVolumeInUnits(rawVolume, RoundingMode.Down);

            // Skip sub-minimum trades rather than rounding UP to the minimum: rounding up would
            // buy more than the drift justifies and defeat the band.
            if (volume < sym.VolumeInUnitsMin)
            {
                Print("[SKIP min-vol] {0}: needed {1:F2} units (< VolumeInUnitsMin {2}). Too small to trade.",
                    h.Name, rawVolume, sym.VolumeInUnitsMin);
                return;
            }

            // (d) Soft margin floor -> hold what we have, add nothing.
            if (blockNewExposure)
            {
                Print("[SKIP soft-floor] {0}: would add {1:F2} units but new exposure is blocked.", h.Name, volume);
                return;
            }

            // (e) GROSS EXPOSURE CAP — checked BEFORE the order. Refuse if this add would push
            //     total gross notional over MaxGrossLeverage * Equity.
            double grossBefore = TotalGrossNotional();
            double addValue = volume * notionalPerUnit;
            double cap = MaxGrossLeverage * Account.Equity;
            if (grossBefore + addValue > cap)
            {
                Print("[REFUSE gross-cap] {0}: gross {1:F2} + add {2:F2} would exceed cap {3:F2} " +
                      "(MaxGrossLev {4}). Refusing.", h.Name, grossBefore, addValue, cap, MaxGrossLeverage);
                return;
            }

            // (f) Execute. No stop-loss / take-profit — exposure caps are the risk control.
            var result = ExecuteMarketOrder(TradeType.Buy, h.Name, volume, BotLabel);
            if (result.IsSuccessful)
                Print("[BUY] {0}: +{1:F2} units (~{2:F2} notional). {3:F2}->{4:F2} vs target {5:F2}.",
                    h.Name, volume, addValue, currentNotional, currentNotional + addValue, targetNotional);
            else
                Print("[ERROR] {0}: buy of {1:F2} units failed: {2}", h.Name, volume, result.Error);
        }

        // =================================================================== Margin hard-floor reduction
        //  The only routine selling path. Compute a single proportional cut that lifts the
        //  margin level back above the hard floor (with a small cushion), then apply it to
        //  every position. MarginLevel = Equity / UsedMargin * 100, and UsedMargin scales with
        //  position size, so cutting each position by fraction f raises MarginLevel by ~1/(1-f).
        private void ReduceProRata(double currentMarginLevel)
        {
            double target = HardFloorMarginLevelPercent * 1.10; // aim a little above the floor
            if (currentMarginLevel <= 0)
                return;

            // fractionToKeep = currentML / targetML ; fractionToCut = 1 - that.
            double fractionToCut = 1.0 - (currentMarginLevel / target);
            fractionToCut = Math.Max(0.0, Math.Min(1.0, fractionToCut));
            if (fractionToCut <= 0)
                return;

            foreach (var pos in Positions.FindAll(BotLabel))
            {
                try
                {
                    var sym = Symbols.GetSymbol(pos.SymbolName);
                    double reduceRaw = pos.VolumeInUnits * fractionToCut;
                    double reduceVol = sym.NormalizeVolumeInUnits(reduceRaw, RoundingMode.Down);
                    if (reduceVol < sym.VolumeInUnitsMin || reduceVol >= pos.VolumeInUnits)
                        continue; // too small to act on, or would over-close.

                    var res = ClosePosition(pos, reduceVol);
                    if (res.IsSuccessful)
                        Print("[REDUCE] {0}: cut {1:F2} units ({2:P0}) to restore margin.",
                            pos.SymbolName, reduceVol, fractionToCut);
                    else
                        Print("[ERROR] {0}: pro-rata reduce failed: {1}", pos.SymbolName, res.Error);
                }
                catch (Exception ex)
                {
                    Print("[ERROR] {0}: pro-rata reduce threw, skipping: {1}", pos.SymbolName, ex.Message);
                }
            }
        }

        private void FlattenAll()
        {
            foreach (var pos in Positions.FindAll(BotLabel))
            {
                try
                {
                    var res = ClosePosition(pos);
                    if (!res.IsSuccessful)
                        Print("[ERROR] flatten {0} failed: {1}", pos.SymbolName, res.Error);
                }
                catch (Exception ex)
                {
                    Print("[ERROR] flatten {0} threw: {1}", pos.SymbolName, ex.Message);
                }
            }
        }

        // =================================================================== Notional helpers
        //  Notional value in the account (deposit) currency, currency-agnostic:
        //    PipValue is the deposit-currency value of ONE pip for ONE unit of volume, so the
        //    value of a full price move for one unit is (price / PipSize) * PipValue, i.e. the
        //    per-unit notional. Multiply by volume for the position notional.
        private static double NotionalPerUnit(Symbol sym)
        {
            if (sym.PipSize <= 0)
                return 0;
            return (sym.Bid / sym.PipSize) * sym.PipValue;
        }

        private double CurrentNotional(Symbol sym)
        {
            double perUnit = NotionalPerUnit(sym);
            double units = Positions.FindAll(BotLabel, sym.Name)
                .Where(p => p.TradeType == TradeType.Buy)
                .Sum(p => p.VolumeInUnits);
            return units * perUnit;
        }

        private double TotalGrossNotional()
        {
            double gross = 0;
            foreach (var h in _holdings)
                gross += Math.Abs(CurrentNotional(h.Symbol));
            return gross;
        }

        // =================================================================== Schedule
        private bool IsRebalanceDue()
        {
            var now = Server.Time.Date;
            if (_lastRebalanceDate == DateTime.MinValue)
                return true; // never rebalanced -> do it once at start.

            switch (Schedule)
            {
                case RebalanceSchedule.Daily:
                    return now > _lastRebalanceDate;
                case RebalanceSchedule.Weekly:
                    return (now - _lastRebalanceDate).TotalDays >= 7;
                case RebalanceSchedule.Monthly:
                    return now.Year != _lastRebalanceDate.Year || now.Month != _lastRebalanceDate.Month;
                default:
                    return false;
            }
        }

        // =================================================================== Spread sampling
        //  One spread reading per symbol per day builds the trailing 20-sample ("20-day")
        //  median the spread guard compares against.
        private void SampleSpreads()
        {
            foreach (var h in _holdings)
            {
                try
                {
                    double spread = h.Symbol.Spread;
                    if (spread <= 0)
                        continue;
                    h.DailySpreadSamples.Add(spread);
                    if (h.DailySpreadSamples.Count > 20)
                        h.DailySpreadSamples.RemoveAt(0);
                }
                catch (Exception ex)
                {
                    Print("[WARN] {0}: spread sample failed: {1}", h.Name, ex.Message);
                }
            }
        }

        // =================================================================== Cost / financing CSV
        private void InitCsv()
        {
            try
            {
                string dir = string.IsNullOrWhiteSpace(LogDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "cAlgo", "Data", "EqualWeightPortfolioBot")
                    : LogDirectory;
                Directory.CreateDirectory(dir);
                _csvPath = Path.Combine(dir, string.Format("swap_cost_{0}.csv", Account.Number));

                if (!File.Exists(_csvPath))
                {
                    File.AppendAllText(_csvPath,
                        "timestamp_utc,equity,balance,total_gross_notional," +
                        "swap_total_since_inception,swap_annualised_pct_of_avg_equity," +
                        "symbol,position_volume,unrealised_pnl,cumulative_swap" +
                        Environment.NewLine);
                }
                Print("[CSV] Logging cost/financing to {0}", _csvPath);
            }
            catch (Exception ex)
            {
                // Never let a logging failure take down the trading logic.
                Print("[WARN] CSV init failed ({0}). Instrumentation disabled.", ex.Message);
                _csvPath = null;
            }
        }

        private void WriteCsvRow()
        {
            if (string.IsNullOrEmpty(_csvPath))
                return;

            try
            {
                // Update the running average-equity accumulator (one sample per CSV write).
                _equitySampleSum += Account.Equity;
                _equitySampleCount++;
                double avgEquity = _equitySampleCount > 0 ? _equitySampleSum / _equitySampleCount : Account.Equity;

                // Swap since inception = swap still accruing on OPEN positions PLUS swap already
                // realised on CLOSED trades (History). History persists on the account, so this
                // total is correct even across bot restarts.
                double openSwap = Positions.FindAll(BotLabel).Sum(p => p.Swap);
                double closedSwap = History.Where(t => t.Label == BotLabel).Sum(t => t.Swap);
                double swapTotal = openSwap + closedSwap;

                // Annualise: swap is (almost always) a negative cost. Express it as a % of
                // average equity, scaled to a year. THIS is the number the backtest omitted.
                double years = Math.Max((Server.Time - _inception).TotalDays / 365.0, 1e-9);
                double swapAnnualisedPct = avgEquity > 0 ? (swapTotal / avgEquity) / years * 100.0 : 0.0;

                double totalGross = TotalGrossNotional();
                string ts = Server.Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                var sb = new System.Text.StringBuilder();
                foreach (var h in _holdings)
                {
                    var positions = Positions.FindAll(BotLabel, h.Name);
                    double vol = positions.Sum(p => p.VolumeInUnits);
                    double upnl = positions.Sum(p => p.NetProfit);   // unrealised, net of costs so far
                    double swap = positions.Sum(p => p.Swap);        // cumulative swap on the open leg

                    sb.Append(ts).Append(',')
                      .Append(F(Account.Equity)).Append(',')
                      .Append(F(Account.Balance)).Append(',')
                      .Append(F(totalGross)).Append(',')
                      .Append(F(swapTotal)).Append(',')
                      .Append(F(swapAnnualisedPct)).Append(',')
                      .Append(Csv(h.Name)).Append(',')
                      .Append(F(vol)).Append(',')
                      .Append(F(upnl)).Append(',')
                      .Append(F(swap))
                      .Append(Environment.NewLine);
                }

                File.AppendAllText(_csvPath, sb.ToString());

                Print("[CSV] {0}  equity={1:F2}  gross={2:F2}  swapTotal={3:F2}  swapAnnualised={4:F3}% of avg equity",
                    ts, Account.Equity, totalGross, swapTotal, swapAnnualisedPct);
            }
            catch (Exception ex)
            {
                Print("[WARN] CSV write failed: {0}", ex.Message);
            }
        }

        private static string F(double v) => v.ToString("F2", CultureInfo.InvariantCulture);

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            if (s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
