using System;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    public enum GridStyle
    {
        WithTheMove,
        AgainstTheMove
    }

    // Gold grid bot. Places a ladder of pending buy and sell orders around the price,
    // then closes the whole basket together on profit, loss, or timeout.
    // WithTheMove:    buy stops above, sell stops below (adds as price keeps moving).
    // AgainstTheMove: buy limits below, sell limits above (adds as price goes against it).
    // HIGH RISK: the account can be emptied, especially a small one.
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class GoldGridBot : Robot
    {
        [Parameter("Allow LIVE account", Group = "Safety", DefaultValue = false)]
        public bool AllowLive { get; set; }

        [Parameter("Close all at loss %", Group = "Safety", DefaultValue = 8.0, MinValue = 2.0, MaxValue = 60.0, Step = 1.0)]
        public double LossLimitPercent { get; set; }

        [Parameter("Stop for the day at loss %", Group = "Safety", DefaultValue = 50.0, MinValue = 3.0, MaxValue = 90.0, Step = 1.0)]
        public double DailyLossPercent { get; set; }

        [Parameter("Close before weekend", Group = "Safety", DefaultValue = true)]
        public bool CloseBeforeWeekend { get; set; }

        [Parameter("Style", Group = "Grid", DefaultValue = GridStyle.WithTheMove)]
        public GridStyle Style { get; set; }

        [Parameter("Orders on each side", Group = "Grid", DefaultValue = 5, MinValue = 1, MaxValue = 30)]
        public int LevelsPerSide { get; set; }

        // Lot size grows with the balance: 100 -> 0.01, 200 -> 0.02 ... up to the maximum.
        [Parameter("Balance for each 0.01 lot", Group = "Lot size", DefaultValue = 100, MinValue = 10)]
        public double BalancePerStep { get; set; }

        [Parameter("Max lots per order", Group = "Lot size", DefaultValue = 0.10, MinValue = 0.01, MaxValue = 5.0, Step = 0.01)]
        public double MaxLots { get; set; }

        [Parameter("Distance between orders (x ATR)", Group = "Grid", DefaultValue = 0.5, MinValue = 0.1, MaxValue = 5.0, Step = 0.1)]
        public double StepAtr { get; set; }

        [Parameter("Rebuild unused grid after (minutes)", Group = "Grid", DefaultValue = 30, MinValue = 5)]
        public int RebuildMinutes { get; set; }

        [Parameter("Close all at profit %", Group = "Exit", DefaultValue = 6.5, MinValue = 0.1, MaxValue = 100.0, Step = 0.1)]
        public double WinTargetPercent { get; set; }

        // 100 closes the basket the moment the target is reached.
        [Parameter("Keep % of best profit", Group = "Exit", DefaultValue = 100.0, MinValue = 10.0, MaxValue = 100.0, Step = 5.0)]
        public double KeepPercent { get; set; }

        [Parameter("Max basket time (hours)", Group = "Exit", DefaultValue = 12, MinValue = 1)]
        public int MaxBasketHours { get; set; }

        private const string BotLabel = "GoldGridBot";
        private const int AtrPeriod = 14;
        private const string Version = "v9";

        private AverageTrueRange _atr;
        private bool _ready;
        private bool _closing;
        private string _closeReason = "";
        private DateTime _day;
        private double _dayBalance;
        private double _closedToday;
        private double _floatAtDayStart;
        private bool _halted;
        private double _bestProfit;
        private DateTime _gridTime;
        private DateTime _nextAction;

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

            _atr = Indicators.AverageTrueRange(Bars, AtrPeriod, MovingAverageType.Exponential);

            // The cloud keeps no files, so today's result is rebuilt from account history.
            _day = Server.Time.Date;
            _closedToday = History
                .Where(t => t.Label == BotLabel && t.SymbolName == SymbolName && t.ClosingTime.Date == _day)
                .Sum(t => t.NetProfit);
            _dayBalance = Account.Balance - _closedToday;
            _gridTime = Server.Time;

            Positions.Closed += OnPositionClosed;
            _ready = true;
            Timer.Start(1);

            Print("GoldGridBot {0}: closes all at +{1}% or -{2}% of the balance.", Version, WinTargetPercent, LossLimitPercent);
            if (MyPositions().Length > 0)
                Print("Taking over {0} positions that are already open.", MyPositions().Length);

            Print("Started on {0} {1}. Balance {2:F2}. Smallest trade: {3} units. Spread {4}. Margin per order {5:F2}.",
                SymbolName, Bars.TimeFrame, Account.Balance, Symbol.VolumeInUnitsMin,
                Math.Round(Symbol.Spread, Symbol.Digits), MarginPerOrder());
        }

        protected override void OnTick()
        {
            Check();
        }

        // Also checked every second, so an exit never waits for the next price change.
        protected override void OnTimer()
        {
            Check();
        }

        protected override void OnStop()
        {
            if (_ready && (MyPositions().Length > 0 || MyOrders().Length > 0))
                Print("WARNING: bot stopped. Open positions and orders are no longer managed.");
        }

        private void Check()
        {
            if (!_ready)
                return;

            var positions = MyPositions();
            var orders = MyOrders();
            var profit = positions.Sum(p => p.NetProfit);

            if (Server.Time.Date != _day)
            {
                _day = Server.Time.Date;
                _dayBalance = Account.Balance;
                _closedToday = 0;
                _floatAtDayStart = profit;
                _halted = false;
            }

            if (!_halted && _closedToday + profit - _floatAtDayStart <= -_dayBalance * DailyLossPercent / 100.0)
            {
                _halted = true;
                Print("Daily loss limit reached. No trading until tomorrow (UTC).");
            }

            if (!_closing && positions.Length > 0)
                CheckExit(positions, orders.Length, profit);

            if (!_closing && (positions.Length > 0 || orders.Length > 0) && (_halted || WeekendNear()))
                BeginClose(_halted ? "daily loss limit" : "weekend");

            if (_closing)
            {
                FinishClose(positions, orders);
                return;
            }

            if (positions.Length > 0 || _halted || WeekendNear() || Server.Time < _nextAction)
                return;

            if (orders.Length > 0)
            {
                if (Server.Time >= _gridTime.AddMinutes(RebuildMinutes))
                    BeginClose("grid not used, rebuilding around the new price");
                return;
            }

            PlaceGrid();
        }

        private void CheckExit(Position[] positions, int ordersLeft, double profit)
        {
            _bestProfit = Math.Max(_bestProfit, profit);

            var target = Account.Balance * WinTargetPercent / 100.0;
            var maxLoss = Account.Balance * LossLimitPercent / 100.0;
            var buys = positions.Where(p => p.TradeType == TradeType.Buy).Sum(p => p.VolumeInUnits);
            var sells = positions.Where(p => p.TradeType == TradeType.Sell).Sum(p => p.VolumeInUnits);

            if (profit <= -maxLoss)
                BeginClose("basket loss limit");
            else if (_bestProfit >= target && profit <= _bestProfit * KeepPercent / 100.0)
                BeginClose("profit taken");
            else if (ordersLeft == 0 && Math.Abs(buys - sells) < Symbol.VolumeInUnitsMin / 2)
                BeginClose("buys and sells cancel out");
            else if (Server.Time >= positions.Min(p => p.EntryTime).AddHours(MaxBasketHours))
                BeginClose("basket too old");
        }

        private void PlaceGrid()
        {
            // Whatever happens below, do not retry on every tick.
            _nextAction = Server.Time.AddSeconds(60);

            var atr = _atr.Result.Last(1);
            if (double.IsNaN(atr) || atr <= 0)
                return;

            var volume = OrderVolume();

            // Orders closer than four spreads would lose to cost alone.
            var step = Math.Max(StepAtr * atr, 4 * Symbol.Spread);

            // Only as many orders as the margin can carry if one whole side fills.
            var margin = MarginPerOrder();
            var affordable = margin > 0 ? (int)(Account.Equity * 0.8 / margin) : LevelsPerSide;
            var levels = Math.Min(LevelsPerSide, affordable);
            if (levels < 1)
            {
                Print("Not enough margin for one order (needs {0:F2}).", margin);
                return;
            }

            // Broker-side stop on every order, in case the bot loses connection.
            var maxLoss = Account.Balance * LossLimitPercent / 100.0;
            var stopPips = Math.Round(Math.Max(maxLoss / (volume * Symbol.PipValue), 1.5 * step / Symbol.PipSize), 1);

            var ask = Symbol.Ask;
            var bid = Symbol.Bid;
            var placed = 0;

            for (var i = 1; i <= levels; i++)
            {
                TradeResult up, down;
                var above = Math.Round(ask + i * step, Symbol.Digits);
                var below = Math.Round(bid - i * step, Symbol.Digits);

                if (Style == GridStyle.WithTheMove)
                {
                    up = PlaceStopOrder(TradeType.Buy, SymbolName, volume, above, BotLabel, stopPips, null);
                    down = PlaceStopOrder(TradeType.Sell, SymbolName, volume, below, BotLabel, stopPips, null);
                }
                else
                {
                    up = PlaceLimitOrder(TradeType.Sell, SymbolName, volume, above, BotLabel, stopPips, null);
                    down = PlaceLimitOrder(TradeType.Buy, SymbolName, volume, below, BotLabel, stopPips, null);
                }

                if (!up.IsSuccessful || !down.IsSuccessful)
                {
                    Print("Order refused: {0}", up.IsSuccessful ? down.Error : up.Error);
                    BeginClose("grid incomplete");
                    return;
                }

                placed += 2;
            }

            _bestProfit = 0;
            _gridTime = Server.Time;
            Print("Grid placed: {0} orders of {1} lots, {2} apart, stop {3} pips. Asked for {4} per side, margin allows {5}.",
                placed, Symbol.VolumeInUnitsToQuantity(volume), Math.Round(step, Symbol.Digits), stopPips, LevelsPerSide, affordable);
        }

        private void BeginClose(string reason)
        {
            _closing = true;
            _closeReason = reason;
            _nextAction = Server.Time;
        }

        // Cancels orders first so nothing new opens, and keeps retrying until all is flat.
        private void FinishClose(Position[] positions, PendingOrder[] orders)
        {
            if (positions.Length == 0 && orders.Length == 0)
            {
                Print("Basket closed: {0}. Balance {1:F2}.", _closeReason, Account.Balance);
                _closing = false;
                _bestProfit = 0;
                _nextAction = Server.Time.AddSeconds(30);
                return;
            }

            if (Server.Time < _nextAction)
                return;

            _nextAction = Server.Time.AddSeconds(5);

            foreach (var o in orders)
                CancelPendingOrder(o);

            foreach (var p in positions)
            {
                var result = ClosePosition(p);
                if (!result.IsSuccessful)
                    Print("Close failed: {0}", result.Error);
            }
        }

        private void OnPositionClosed(PositionClosedEventArgs args)
        {
            var p = args.Position;
            if (p.Label == BotLabel && p.SymbolName == SymbolName)
                _closedToday += p.NetProfit;
        }

        private double MarginPerOrder()
        {
            return Symbol.GetEstimatedMargin(TradeType.Buy, OrderVolume());
        }

        private double OrderVolume()
        {
            var steps = Math.Max(1, Math.Floor(Account.Balance / BalancePerStep));
            var lots = Math.Min(steps * 0.01, MaxLots);
            var volume = Math.Max(Symbol.QuantityToVolumeInUnits(lots), Symbol.VolumeInUnitsMin);
            return Symbol.NormalizeVolumeInUnits(volume, RoundingMode.ToNearest);
        }

        private bool WeekendNear()
        {
            return CloseBeforeWeekend && Server.Time.DayOfWeek == DayOfWeek.Friday && Server.Time.Hour >= 19;
        }

        private Position[] MyPositions()
        {
            return Positions.FindAll(BotLabel, SymbolName);
        }

        private PendingOrder[] MyOrders()
        {
            return PendingOrders.Where(o => o.Label == BotLabel && o.SymbolName == SymbolName).ToArray();
        }
    }
}
