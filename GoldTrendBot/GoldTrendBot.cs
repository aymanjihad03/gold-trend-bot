using System;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    // Gold trend bot: EMA 50/200 trend filter, breakout entry, ATR trailing stop,
    // adds to WINNING positions only. Works on the timeframe chosen for the instance (h1 suggested).
    // Normal accounts: planned risk of the whole group never exceeds "Risk % per trade".
    // Small accounts: the broker's smallest trade is used even though it risks far more,
    // up to "Small account max risk %". This can empty the account in a few losses.
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class GoldTrendBot : Robot
    {
        [Parameter("Allow LIVE account", Group = "Safety", DefaultValue = false)]
        public bool AllowLive { get; set; }

        [Parameter("Risk % per trade", Group = "Safety", DefaultValue = 1.0, MinValue = 0.1, MaxValue = 2.0, Step = 0.1)]
        public double RiskPercent { get; set; }

        [Parameter("Max daily loss %", Group = "Safety", DefaultValue = 3.0, MinValue = 0.5, MaxValue = 10.0, Step = 0.5)]
        public double MaxDailyLossPercent { get; set; }

        [Parameter("Small account mode", Group = "Small account", DefaultValue = true)]
        public bool SmallAccountMode { get; set; }

        [Parameter("Small account max risk %", Group = "Small account", DefaultValue = 30.0, MinValue = 5.0, MaxValue = 50.0, Step = 5.0)]
        public double SmallMaxRiskPercent { get; set; }

        [Parameter("Max spread (% of ATR)", Group = "Safety", DefaultValue = 15.0, MinValue = 1.0, MaxValue = 100.0)]
        public double MaxSpreadPercentOfAtr { get; set; }

        [Parameter("Fast EMA", Group = "Strategy", DefaultValue = 50, MinValue = 5)]
        public int FastPeriod { get; set; }

        [Parameter("Slow EMA", Group = "Strategy", DefaultValue = 200, MinValue = 20)]
        public int SlowPeriod { get; set; }

        [Parameter("Breakout candles", Group = "Strategy", DefaultValue = 20, MinValue = 5)]
        public int BreakoutBars { get; set; }

        [Parameter("ATR period", Group = "Strategy", DefaultValue = 14, MinValue = 5)]
        public int AtrPeriod { get; set; }

        [Parameter("Stop distance (x ATR)", Group = "Strategy", DefaultValue = 2.5, MinValue = 1.0, MaxValue = 10.0, Step = 0.1)]
        public double StopAtr { get; set; }

        [Parameter("Max adds", Group = "Adding", DefaultValue = 2, MinValue = 0, MaxValue = 4)]
        public int MaxAdds { get; set; }

        [Parameter("Add every (x ATR)", Group = "Adding", DefaultValue = 1.0, MinValue = 0.5, MaxValue = 5.0, Step = 0.1)]
        public double AddStepAtr { get; set; }

        private const string BotLabel = "GoldTrendBot";

        private Bars _bars;
        private ExponentialMovingAverage _fast;
        private ExponentialMovingAverage _slow;
        private AverageTrueRange _atr;

        private bool _ready;
        private DateTime _day;
        private double _dayBalance;
        private double _closedToday;
        private double _floatAtDayStart;
        private bool _halted;
        private DateTime _nextCloseTry;

        protected override void OnStart()
        {
            var name = SymbolName.ToUpperInvariant();
            if (!name.Contains("XAU") && !name.Contains("GOLD"))
            {
                Print("STOPPED: this bot trades gold only. Choose XAUUSD.");
                Stop();
                return;
            }

            if (Account.IsLive && !AllowLive)
            {
                Print("STOPPED: this is a LIVE account and 'Allow LIVE account' is off.");
                Stop();
                return;
            }

            if (FastPeriod >= SlowPeriod)
            {
                Print("STOPPED: Fast EMA must be smaller than Slow EMA.");
                Stop();
                return;
            }

            _bars = Bars;
            while (_bars.Count < SlowPeriod * 3 && _bars.LoadMoreHistory() > 0) { }

            _fast = Indicators.ExponentialMovingAverage(_bars.ClosePrices, FastPeriod);
            _slow = Indicators.ExponentialMovingAverage(_bars.ClosePrices, SlowPeriod);
            _atr = Indicators.AverageTrueRange(_bars, AtrPeriod, MovingAverageType.Exponential);

            // The cloud keeps no files, so today's result is rebuilt from account history.
            _day = Server.Time.Date;
            _closedToday = History
                .Where(t => t.Label == BotLabel && t.SymbolName == SymbolName && t.ClosingTime.Date == _day)
                .Sum(t => t.NetProfit);
            _dayBalance = Account.Balance - _closedToday;

            Positions.Closed += OnPositionClosed;
            _bars.BarOpened += OnNewCandle;
            _ready = true;

            Print("Started on {0} {1}. Balance {2:F2}. Smallest trade: {3} units. Spread {4}.",
                SymbolName, _bars.TimeFrame, Account.Balance, Symbol.VolumeInUnitsMin, Math.Round(Symbol.Spread, Symbol.Digits));
        }

        protected override void OnTick()
        {
            if (!_ready)
                return;

            var mine = MyPositions();

            if (Server.Time.Date != _day)
            {
                _day = Server.Time.Date;
                _dayBalance = Account.Balance;
                _closedToday = 0;
                _floatAtDayStart = mine.Sum(p => p.NetProfit);
                _halted = false;
            }

            var todayResult = _closedToday + mine.Sum(p => p.NetProfit) - _floatAtDayStart;

            if (!_halted && todayResult <= -DailyLossLimit())
            {
                _halted = true;
                Print("Daily loss limit reached ({0:F2}). No trading until tomorrow (UTC).", todayResult);
            }

            if (_halted && mine.Length > 0 && Server.Time >= _nextCloseTry)
            {
                _nextCloseTry = Server.Time.AddSeconds(30);
                CloseAll("daily loss limit");
            }
        }

        // Runs once per candle, right after it closes.
        private void OnNewCandle(BarOpenedEventArgs args)
        {
            if (!_ready || _halted || _bars.Count < SlowPeriod + BreakoutBars + 5)
                return;

            var fast = _fast.Result.Last(1);
            var slow = _slow.Result.Last(1);
            var atr = _atr.Result.Last(1);
            var close = _bars.ClosePrices.Last(1);

            if (double.IsNaN(slow) || double.IsNaN(atr) || atr <= 0)
                return;

            var trend = fast > slow ? TradeType.Buy : TradeType.Sell;
            var mine = MyPositions();

            if (mine.Length > 0)
            {
                if (mine[0].TradeType != trend)
                {
                    CloseAll("trend changed");
                    return;
                }

                TrailStops(mine, close, atr);
                TryAdd(atr);
                return;
            }

            TryFirstEntry(trend, close, atr);
        }

        private void TryFirstEntry(TradeType trend, double close, double atr)
        {
            var highest = double.MinValue;
            var lowest = double.MaxValue;
            for (var i = 2; i <= BreakoutBars + 1; i++)
            {
                highest = Math.Max(highest, _bars.HighPrices.Last(i));
                lowest = Math.Min(lowest, _bars.LowPrices.Last(i));
            }

            var signal = trend == TradeType.Buy ? close > highest : close < lowest;
            if (!signal || !SpreadOk(atr))
                return;

            var distance = StopAtr * atr;
            var smallestLoss = LossOfSmallestTrade(distance);

            if (!SmallAccountMode || smallestLoss <= RiskMoney())
            {
                Open(trend, distance, RiskMoney(), "entry", false);
                return;
            }

            // Small account: smallest trade, with the stop pulled closer if needed
            // so that one loss stays within the small-account limit.
            var allowed = SmallRiskMoney();
            if (smallestLoss > allowed)
                distance *= allowed / smallestLoss;

            if (distance < 4 * Symbol.Spread)
            {
                Print("Skipped entry: the balance is too small for a usable stop.");
                return;
            }

            Open(trend, distance, allowed, "entry (small account)", true);
        }

        private void TryAdd(double atr)
        {
            var mine = MyPositions();
            if (mine.Length == 0 || mine.Length > MaxAdds || mine.Any(p => p.NetProfit <= 0 || !p.StopLoss.HasValue))
                return;

            var side = mine[0].TradeType;
            var buy = side == TradeType.Buy;
            var price = buy ? Symbol.Ask : Symbol.Bid;
            var lastEntry = buy ? mine.Max(p => p.EntryPrice) : mine.Min(p => p.EntryPrice);
            var moved = buy ? price - lastEntry : lastEntry - price;

            if (moved < AddStepAtr * atr || !SpreadOk(atr))
                return;

            // The new position shares the group's stop. It only gets the risk that the
            // tightened stops have freed, so the group stays within one trade's risk.
            var stop = buy ? mine.Max(p => p.StopLoss.Value) : mine.Min(p => p.StopLoss.Value);
            var distance = buy ? price - stop : stop - price;
            if (distance <= 0)
                return;

            var openRisk = mine.Sum(p =>
                (buy ? p.EntryPrice - p.StopLoss.Value : p.StopLoss.Value - p.EntryPrice)
                / Symbol.PipSize * Symbol.PipValue * p.VolumeInUnits);

            var available = Math.Min(RiskMoney(), RiskMoney() - openRisk);
            var smallestLoss = LossOfSmallestTrade(distance);

            if (available >= smallestLoss)
                Open(side, distance, available, "add " + mine.Length, false);
            else if (SmallAccountMode && openRisk + smallestLoss <= SmallRiskMoney())
                Open(side, distance, smallestLoss, "add " + mine.Length + " (small account)", true);
        }

        private void Open(TradeType side, double stopDistance, double riskMoney, string reason, bool smallestTrade)
        {
            var stopPips = Math.Round(stopDistance / Symbol.PipSize, 1);
            var rawVolume = riskMoney / (stopPips * Symbol.PipValue);
            var volume = Symbol.NormalizeVolumeInUnits(Math.Min(rawVolume, Symbol.VolumeInUnitsMax), RoundingMode.Down);

            // Only small-account mode may use the broker's minimum when the risk rule says less.
            if (smallestTrade)
                volume = Symbol.VolumeInUnitsMin;
            else if (rawVolume < Symbol.VolumeInUnitsMin || volume < Symbol.VolumeInUnitsMin)
            {
                Print("Skipped {0}: smallest trade would risk {1:F2}, allowed is {2:F2}.",
                    reason, Symbol.VolumeInUnitsMin * stopPips * Symbol.PipValue, riskMoney);
                return;
            }

            var result = ExecuteMarketOrder(side, SymbolName, volume, BotLabel, stopPips, null);
            if (!result.IsSuccessful)
            {
                Print("Order failed ({0}): {1}", reason, result.Error);
                return;
            }

            // A position without a stop is never left open.
            if (!result.Position.StopLoss.HasValue)
            {
                Print("Broker did not set the stop loss. Closing the position.");
                ClosePosition(result.Position);
                return;
            }

            Print("{0} {1}: {2} units at {3}, stop {4}.",
                side, reason, volume, result.Position.EntryPrice, result.Position.StopLoss);
        }

        private void TrailStops(Position[] mine, double close, double atr)
        {
            var buy = mine[0].TradeType == TradeType.Buy;
            var target = Math.Round(buy ? close - StopAtr * atr : close + StopAtr * atr, Symbol.Digits);

            // The market has already jumped past the new level; the old stop stays in force.
            if (buy ? target >= Symbol.Bid : target <= Symbol.Ask)
                return;

            foreach (var p in mine)
            {
                // Stops only ever move in the direction that reduces risk.
                var better = !p.StopLoss.HasValue || (buy ? target > p.StopLoss.Value : target < p.StopLoss.Value);
                if (!better)
                    continue;

                var result = p.ModifyStopLossPrice(target);
                if (!result.IsSuccessful)
                    Print("Could not move stop: {0}", result.Error);
            }
        }

        private void CloseAll(string reason)
        {
            foreach (var p in MyPositions())
            {
                var result = ClosePosition(p);
                Print(result.IsSuccessful ? "Closed ({0})." : "Close failed ({0}): {1}", reason, result.Error);
            }
        }

        private void OnPositionClosed(PositionClosedEventArgs args)
        {
            var p = args.Position;
            if (p.Label != BotLabel || p.SymbolName != SymbolName)
                return;

            _closedToday += p.NetProfit;
            Print("Position closed ({0}). Result {1:F2}.", args.Reason, p.NetProfit);
        }

        private Position[] MyPositions()
        {
            return Positions.FindAll(BotLabel, SymbolName);
        }

        private double RiskMoney()
        {
            return Math.Min(Account.Balance, Account.Equity) * RiskPercent / 100.0;
        }

        private double SmallRiskMoney()
        {
            return Math.Min(Account.Balance, Account.Equity) * SmallMaxRiskPercent / 100.0;
        }

        private double LossOfSmallestTrade(double stopDistance)
        {
            return Symbol.VolumeInUnitsMin * stopDistance / Symbol.PipSize * Symbol.PipValue;
        }

        // Normally "Max daily loss %". On a small account that would stop the bot after
        // the first dip, so the limit becomes two full losing trades if that is larger.
        private double DailyLossLimit()
        {
            var limit = _dayBalance * MaxDailyLossPercent / 100.0;
            var atr = _atr.Result.Last(1);
            if (!SmallAccountMode || double.IsNaN(atr) || atr <= 0)
                return limit;

            var oneLoss = Math.Min(LossOfSmallestTrade(StopAtr * atr), _dayBalance * SmallMaxRiskPercent / 100.0);
            return Math.Max(limit, 2 * oneLoss);
        }

        private bool SpreadOk(double atr)
        {
            return Symbol.Spread <= atr * MaxSpreadPercentOfAtr / 100.0;
        }
    }
}
