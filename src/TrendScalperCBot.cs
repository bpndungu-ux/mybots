using System;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class TrendScalperCBot : Robot
    {
        [Parameter("Fast EMA Period", Group = "Trend", DefaultValue = 9, MinValue = 2)]
        public int FastEmaPeriod { get; set; }

        [Parameter("Slow EMA Period", Group = "Trend", DefaultValue = 21, MinValue = 3)]
        public int SlowEmaPeriod { get; set; }

        [Parameter("ADX Period", Group = "Trend", DefaultValue = 14, MinValue = 2)]
        public int AdxPeriod { get; set; }

        [Parameter("ADX Threshold", Group = "Trend", DefaultValue = 20, MinValue = 0)]
        public double AdxThreshold { get; set; }

        [Parameter("Stop Loss (pips)", Group = "Risk", DefaultValue = 10, MinValue = 1)]
        public double StopLossPips { get; set; }

        [Parameter("Take Profit (pips)", Group = "Risk", DefaultValue = 15, MinValue = 1)]
        public double TakeProfitPips { get; set; }

        [Parameter("Risk Per Trade (%)", Group = "Risk", DefaultValue = 1.0, MinValue = 0.1, MaxValue = 100)]
        public double RiskPercent { get; set; }

        [Parameter("Max Spread (pips)", Group = "Risk", DefaultValue = 2.0, MinValue = 0)]
        public double MaxSpreadPips { get; set; }

        [Parameter("Exit On Trend Reversal", Group = "Risk", DefaultValue = true)]
        public bool ExitOnReversal { get; set; }

        [Parameter("Label", Group = "General", DefaultValue = "TrendScalper")]
        public string BotLabel { get; set; }

        private ExponentialMovingAverage _fastEma;
        private ExponentialMovingAverage _slowEma;
        private DirectionalMovementSystem _adx;

        protected override void OnStart()
        {
            _fastEma = Indicators.ExponentialMovingAverage(Bars.ClosePrices, FastEmaPeriod);
            _slowEma = Indicators.ExponentialMovingAverage(Bars.ClosePrices, SlowEmaPeriod);
            _adx = Indicators.DirectionalMovementSystem(AdxPeriod);
        }

        protected override void OnBarClosed()
        {
            var position = Positions.Find(BotLabel, SymbolName);
            bool bullishCross = _fastEma.Result.HasCrossedAbove(_slowEma.Result, 1);
            bool bearishCross = _fastEma.Result.HasCrossedBelow(_slowEma.Result, 1);

            if (position != null)
            {
                if (ExitOnReversal)
                {
                    bool reversedAgainstLong = position.TradeType == TradeType.Buy && bearishCross;
                    bool reversedAgainstShort = position.TradeType == TradeType.Sell && bullishCross;

                    if (reversedAgainstLong || reversedAgainstShort)
                        ClosePosition(position);
                }

                return;
            }

            if (!bullishCross && !bearishCross)
                return;

            if (_adx.ADX.LastValue < AdxThreshold)
                return;

            if (CurrentSpreadInPips() > MaxSpreadPips)
                return;

            if (bullishCross)
                TryEnter(TradeType.Buy);
            else if (bearishCross)
                TryEnter(TradeType.Sell);
        }

        private void TryEnter(TradeType tradeType)
        {
            var volume = CalculateVolume();

            if (volume <= 0)
                return;

            ExecuteMarketOrder(tradeType, SymbolName, volume, BotLabel, StopLossPips, TakeProfitPips);
        }

        private double CalculateVolume()
        {
            var riskAmount = Account.Balance * (RiskPercent / 100.0);
            var volumeInUnits = riskAmount / (StopLossPips * Symbol.PipValue);

            return Symbol.NormalizeVolumeInUnits(volumeInUnits, RoundingMode.Down);
        }

        private double CurrentSpreadInPips()
        {
            return Symbol.Spread / Symbol.PipSize;
        }
    }
}
