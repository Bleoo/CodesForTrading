#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NinjaTrader.Cbi;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public class PositionSyncAndBE : Strategy
    {
        private Button beButton;
        private Grid chartGrid;
        // 每次启动生成独立标识。
        // 只有本实例创建、且 OCO ID 在本实例集合中的订单才会被管理。
        // 不识别、不接管任何旧版本的 AutoSL / AutoTP。
        private string instanceToken;
        private string stopOrderName;
        private string targetOrderName;

        private bool accountEventsSubscribed;
        private bool initialized;

        private readonly object syncLock = new object();
        private bool isProcessingSnapshot;
        private bool hasPendingSnapshot;
        private MarketPosition pendingSide = MarketPosition.Flat;
        private int pendingQuantity;
        private double pendingAveragePrice;

        private MarketPosition latestSide = MarketPosition.Flat;
        private int latestQuantity;
        private double latestAveragePrice;

        // 上一次观察到的账户方向。启动时已有的仓位只作为基线，不接管。
        private MarketPosition lastObservedSide = MarketPosition.Flat;

        // 当前是否由本实例管理一轮新开仓，以及该轮的方向和 OCO。
        private bool isManagingPosition;
        private MarketPosition managedSide = MarketPosition.Flat;
        private string activeOcoId;

        // 平仓/反向后，等本实例旧订单确认终止，再创建新一轮 bracket。
        private bool pendingBracketCreation;
        private MarketPosition pendingBracketSide = MarketPosition.Flat;
        private int pendingBracketQuantity;
        private double pendingBracketAveragePrice;

        // 仅保存本实例在运行期间实际创建的 OCO ID。
        private readonly HashSet<string> ownedOcoIds = new HashSet<string>(StringComparer.Ordinal);

        private bool startupExistingPositionWarningPrinted;

        [NinjaScriptProperty]
        [Range(0.01, 1000000.0)]
        [Display(Name = "初始止损风险金额", Description = "按整个初始持仓的金额预算计算止损距离；MNQ/NQ 的金额单位为 USD。持仓数量变化后只同步订单数量，不重新计算价格。", Order = 1, GroupName = "风控参数")]
        public double StopLossRiskAmount { get; set; }

        [NinjaScriptProperty]
        [Range(0.01, 1000000.0)]
        [Display(Name = "初始止盈目标金额", Description = "按整个初始持仓的目标金额计算止盈距离；MNQ/NQ 的金额单位为 USD。可独立设置止盈金额。", Order = 2, GroupName = "风控参数")]
        public double TakeProfitTargetAmount { get; set; }

        [NinjaScriptProperty]
        [Range(0, 50)]
        [Display(Name = "保本偏移 (Ticks)", Description = "0=移动到持仓均价；正数=锁定对应 Tick 数", Order = 3, GroupName = "风控参数")]
        public int BreakevenOffsetTicks { get; set; }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "只管理本实例创建的自动止损止盈：初始距离按金额预算和开仓数量计算；持仓变化只同步数量，价格不重算；平仓撤销本实例订单；Move to BE 仅移动本实例止损价格。";
                Name = "PositionSyncAndBE";
                Calculate = Calculate.OnEachTick;
                IsOverlay = true;

                StopLossRiskAmount = 10.0;
                TakeProfitTargetAmount = 20.0;
                BreakevenOffsetTicks = 2;
            }
            else if (State == State.Realtime)
            {
                if (Account == null)
                {
                    Print("[启动失败] 当前策略没有绑定账户。");
                    return;
                }

                if (initialized)
                    return;

                instanceToken = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                stopOrderName = "PS7SL" + instanceToken;
                targetOrderName = "PS7TP" + instanceToken;

                // 第一次读取只建立基线：不接管策略启动前已经存在的仓位或订单。
                MarketPosition initialSide;
                int initialQuantity;
                double initialAveragePrice;
                ReadAccountPosition(out initialSide, out initialQuantity, out initialAveragePrice);
                SetInitialPositionBaseline(initialSide, initialQuantity, initialAveragePrice);

                Account.PositionUpdate += OnAccountPositionUpdate;
                Account.OrderUpdate += OnAccountOrderUpdate;
                accountEventsSubscribed = true;
                initialized = true;

                Print(string.Format("[启动成功] 账户={0} | 合约={1} | 本实例订单标识={2}",
                    Account.Name, Instrument.FullName, instanceToken));
                Print("[订单管理规则] 仅管理本实例创建的订单；不识别、不修改、不撤销旧版本或手动订单。");

                if (ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(() => CreateBEButton());

                // 订阅后重新读取一次，弥补建立基线与订阅事件之间可能发生的仓位变化。
                MarketPosition currentSide;
                int currentQuantity;
                double currentAveragePrice;
                ReadAccountPosition(out currentSide, out currentQuantity, out currentAveragePrice);
                QueuePositionSnapshot(currentSide, currentAveragePrice, currentQuantity);
            }
            else if (State == State.Terminated)
            {
                if (Account != null && accountEventsSubscribed)
                {
                    Account.PositionUpdate -= OnAccountPositionUpdate;
                    Account.OrderUpdate -= OnAccountOrderUpdate;
                    accountEventsSubscribed = false;
                }

                if (ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(() => RemoveBEButton());

                // 停用脚本时不撤销已经提交的保护单；但停用期间不会继续同步数量。
            }
        }

        private void SetInitialPositionBaseline(MarketPosition side, int quantity, double averagePrice)
        {
            if (side == MarketPosition.Flat || quantity <= 0)
            {
                side = MarketPosition.Flat;
                quantity = 0;
            }
            else
            {
                quantity = Math.Abs(quantity);
            }

            lock (syncLock)
            {
                latestSide = side;
                latestQuantity = quantity;
                latestAveragePrice = averagePrice;
                lastObservedSide = side;
            }

            if (side == MarketPosition.Flat)
            {
                Print("[启动基线] 当前空仓，开始监控后续新开仓。");
            }
            else
            {
                startupExistingPositionWarningPrinted = true;
                Print(string.Format(
                    "[启动提醒] 启动时账户已有仓位：方向={0} 数量={1}。本实例不会接管该仓位，也不会处理已有订单；请先平仓，下一次从空仓建立的新仓位才会由本实例管理。",
                    side, quantity));
            }
        }

        private void OnAccountPositionUpdate(object sender, PositionEventArgs e)
        {
            if (State != State.Realtime || e == null || e.Position == null || e.Position.Instrument == null)
                return;

            if (e.Position.Instrument.FullName != Instrument.FullName)
                return;

            MarketPosition side = e.MarketPosition;
            int quantity = side == MarketPosition.Flat ? 0 : Math.Abs(e.Quantity);

            Print(string.Format("[账户持仓快照] 方向={0} 数量={1} 均价={2}",
                side, quantity, e.AveragePrice));

            QueuePositionSnapshot(side, e.AveragePrice, quantity);
        }

        private void OnAccountOrderUpdate(object sender, OrderEventArgs e)
        {
            if (State != State.Realtime || e == null || e.Order == null || e.Order.Instrument == null)
                return;

            if (e.Order.Instrument.FullName != Instrument.FullName)
                return;

            if (!IsOwnedOrder(e.Order))
                return;

            Print(string.Format("[本实例订单状态] 名称={0} 状态={1} 数量={2} 已成交={3} Stop={4} Limit={5}",
                e.Order.Name, e.OrderState, e.Order.Quantity, e.Order.Filled,
                e.Order.StopPrice, e.Order.LimitPrice));

            if (e.OrderState == OrderState.Rejected)
            {
                Print(string.Format("[风险警告] 本实例自动订单被拒绝：{0}。脚本不会擅自重建订单，请检查拒单原因。", e.Order.Name));
            }

            // Submitted / ChangePending / CancelPending 时不重复提交相同操作。
            // 订单状态变化后重新按最新持仓快照核对数量或继续等待撤单。
            QueueLatestPositionSnapshot();
        }

        private void ReadAccountPosition(out MarketPosition side, out int quantity, out double averagePrice)
        {
            side = MarketPosition.Flat;
            quantity = 0;
            averagePrice = 0;

            if (Account == null)
                return;

            lock (Account.Positions)
            {
                foreach (Position position in Account.Positions)
                {
                    if (position.Instrument == null || position.Instrument.FullName != Instrument.FullName)
                        continue;

                    side = position.MarketPosition;
                    quantity = side == MarketPosition.Flat ? 0 : Math.Abs(position.Quantity);
                    averagePrice = position.AveragePrice;
                    return;
                }
            }
        }

        private void QueueLatestPositionSnapshot()
        {
            MarketPosition side;
            int quantity;
            double averagePrice;

            lock (syncLock)
            {
                side = latestSide;
                quantity = latestQuantity;
                averagePrice = latestAveragePrice;
            }

            QueuePositionSnapshot(side, averagePrice, quantity);
        }

        private void QueuePositionSnapshot(MarketPosition side, double averagePrice, int quantity)
        {
            if (side == MarketPosition.Flat || quantity <= 0)
            {
                side = MarketPosition.Flat;
                quantity = 0;
            }
            else
            {
                quantity = Math.Abs(quantity);
            }

            lock (syncLock)
            {
                latestSide = side;
                latestQuantity = quantity;
                latestAveragePrice = averagePrice;

                pendingSide = side;
                pendingQuantity = quantity;
                pendingAveragePrice = averagePrice;
                hasPendingSnapshot = true;

                if (isProcessingSnapshot)
                    return;

                isProcessingSnapshot = true;
            }

            while (true)
            {
                MarketPosition sideToProcess;
                int quantityToProcess;
                double averageToProcess;

                lock (syncLock)
                {
                    if (!hasPendingSnapshot)
                    {
                        isProcessingSnapshot = false;
                        return;
                    }

                    sideToProcess = pendingSide;
                    quantityToProcess = pendingQuantity;
                    averageToProcess = pendingAveragePrice;
                    hasPendingSnapshot = false;
                }

                try
                {
                    ProcessPositionSnapshot(sideToProcess, averageToProcess, quantityToProcess);
                }
                catch (Exception ex)
                {
                    Print("[持仓同步异常] " + ex);
                }
            }
        }

        private void ProcessPositionSnapshot(MarketPosition side, double averagePrice, int quantity)
        {
            if (side == MarketPosition.Flat || quantity <= 0)
            {
                bool hadManagedPosition = isManagingPosition || pendingBracketCreation;

                isManagingPosition = false;
                managedSide = MarketPosition.Flat;
                activeOcoId = null;

                pendingBracketCreation = false;
                pendingBracketSide = MarketPosition.Flat;
                pendingBracketQuantity = 0;
                pendingBracketAveragePrice = 0;

                lastObservedSide = MarketPosition.Flat;

                // 仅撤销本实例创建的订单；不会遍历或撤销手动单、旧版本订单。
                CancelAllOwnedBracketOrders();

                if (hadManagedPosition)
                    Print("[平仓处理] 已立即提交本实例自动止损止盈单的撤单请求。");

                return;
            }

            // 如果新仓位正在等待上一组本实例订单撤销，始终用最新仓位快照更新待创建数量。
            if (pendingBracketCreation)
            {
                pendingBracketSide = side;
                pendingBracketQuantity = quantity;
                pendingBracketAveragePrice = averagePrice;
                lastObservedSide = side;
                CancelAllOwnedBracketOrders();
                TryCreatePendingBracket();
                return;
            }

            if (isManagingPosition)
            {
                // 方向发生变化视为新一轮仓位：先撤销本实例上一组 OCO，确认终止后再创建新组。
                if (side != managedSide)
                {
                    pendingBracketCreation = true;
                    pendingBracketSide = side;
                    pendingBracketQuantity = quantity;
                    pendingBracketAveragePrice = averagePrice;

                    isManagingPosition = false;
                    managedSide = MarketPosition.Flat;
                    activeOcoId = null;
                    lastObservedSide = side;

                    CancelAllOwnedBracketOrders();
                    TryCreatePendingBracket();
                    return;
                }

                lastObservedSide = side;
                SynchronizeOwnedBracketQuantity(activeOcoId, side, quantity);
                return;
            }

            // 只有观察到空仓后的新开仓，或启动后明确发生方向反转，才开始一个新的管理周期。
            // 启动时已存在且方向未变的仓位不会被接管。
            bool isNewPositionCycle = lastObservedSide == MarketPosition.Flat || lastObservedSide != side;

            if (isNewPositionCycle)
            {
                pendingBracketCreation = true;
                pendingBracketSide = side;
                pendingBracketQuantity = quantity;
                pendingBracketAveragePrice = averagePrice;
                lastObservedSide = side;

                CancelAllOwnedBracketOrders();
                TryCreatePendingBracket();
            }
            else
            {
                if (!startupExistingPositionWarningPrinted)
                {
                    startupExistingPositionWarningPrinted = true;
                    Print("[未接管现有仓位] 当前仓位在本实例启动前已存在；本实例不会创建、修改或撤销该仓位的订单。请平仓后再开始新一轮自动管理。");
                }
            }
        }

        private void TryCreatePendingBracket()
        {
            if (!pendingBracketCreation)
                return;

            // 即使是本实例之前创建的订单，也必须等其撤单/成交终态确认后再创建下一组。
            if (HasActiveOwnedBracketOrders())
            {
                CancelAllOwnedBracketOrders();
                return;
            }

            MarketPosition side = pendingBracketSide;
            int quantity = pendingBracketQuantity;
            double averagePrice = pendingBracketAveragePrice;

            pendingBracketCreation = false;
            pendingBracketSide = MarketPosition.Flat;
            pendingBracketQuantity = 0;
            pendingBracketAveragePrice = 0;

            CreateInitialBracketOrders(side, averagePrice, quantity);
        }

        // 根据整笔初始持仓的金额预算计算距离。
        // TickValuePerContract = PointValue * TickSize。
        // DistanceTicks = Amount / (TickValuePerContract * Quantity)。
        // 使用向下取整，避免理论价格风险超过设置金额；若不足 1 Tick，则至少使用 1 Tick 并打印警告。
        private int CalculateDistanceTicksFromAmount(double amount, int quantity, string label)
        {
            if (Instrument == null || Instrument.MasterInstrument == null)
                throw new InvalidOperationException("无法读取当前合约的 MasterInstrument 参数。");

            if (quantity <= 0)
                throw new ArgumentOutOfRangeException("quantity", "持仓数量必须大于 0。");

            double pointValue = Instrument.MasterInstrument.PointValue;
            double instrumentTickSize = Instrument.MasterInstrument.TickSize;
            double tickValuePerContract = pointValue * instrumentTickSize;

            if (double.IsNaN(pointValue) || double.IsInfinity(pointValue) || pointValue <= 0 ||
                double.IsNaN(instrumentTickSize) || double.IsInfinity(instrumentTickSize) || instrumentTickSize <= 0 ||
                double.IsNaN(tickValuePerContract) || double.IsInfinity(tickValuePerContract) || tickValuePerContract <= 0)
            {
                throw new InvalidOperationException(string.Format(
                    "合约每 Tick 价值无效。PointValue={0}, TickSize={1}", pointValue, instrumentTickSize));
            }

            if (double.IsNaN(amount) || double.IsInfinity(amount) || amount <= 0)
                throw new ArgumentOutOfRangeException("amount", "金额必须是大于 0 的有效数字。");

            double rawTicks = amount / (tickValuePerContract * quantity);
            if (double.IsNaN(rawTicks) || double.IsInfinity(rawTicks) || rawTicks > int.MaxValue)
                throw new InvalidOperationException("计算得到的 Tick 距离超出有效范围。");

            int distanceTicks = (int)Math.Floor(rawTicks + 1e-10);
            if (distanceTicks < 1)
            {
                distanceTicks = 1;
                double minimumOneTickRisk = tickValuePerContract * quantity;
                Print(string.Format(
                    "[金额风险警告] {0}金额 {1:F2} 小于当前持仓 1 Tick 的价值 {2:F2}；距离至少为 1 Tick，实际理论金额将超过设置值。",
                    label, amount, minimumOneTickRisk));
            }

            double calculatedAmount = distanceTicks * tickValuePerContract * quantity;
            string instrumentCurrency = Instrument.MasterInstrument.Currency.ToString();
            Print(string.Format(
                "[金额距离计算] {0} | 合约={1} | PointValue={2} | TickSize={3} | 单手Tick价值={4:F4} {5} | 数量={6} | 设置金额={7:F2} | 距离={8} ticks | 理论金额={9:F2} {5}",
                label, Instrument.FullName, pointValue, instrumentTickSize, tickValuePerContract,
                instrumentCurrency, quantity, amount, distanceTicks, calculatedAmount));

            return distanceTicks;
        }

        private void CreateInitialBracketOrders(MarketPosition side, double averagePrice, int quantity)
        {
            if (Account == null || quantity <= 0 || side == MarketPosition.Flat)
                return;

            OrderAction exitAction = side == MarketPosition.Long
                ? OrderAction.Sell
                : OrderAction.BuyToCover;

            // 风险金额按创建 bracket 时的当前持仓数量计算。之后加减仓只同步订单数量，价格不重算。
            int stopDistanceTicks = CalculateDistanceTicksFromAmount(StopLossRiskAmount, quantity, "初始止损");
            int targetDistanceTicks = CalculateDistanceTicksFromAmount(TakeProfitTargetAmount, quantity, "初始止盈");
            double instrumentTickSize = Instrument.MasterInstrument.TickSize;

            double stopPrice = side == MarketPosition.Long
                ? Instrument.MasterInstrument.RoundToTickSize(averagePrice - stopDistanceTicks * instrumentTickSize)
                : Instrument.MasterInstrument.RoundToTickSize(averagePrice + stopDistanceTicks * instrumentTickSize);

            double targetPrice = side == MarketPosition.Long
                ? Instrument.MasterInstrument.RoundToTickSize(averagePrice + targetDistanceTicks * instrumentTickSize)
                : Instrument.MasterInstrument.RoundToTickSize(averagePrice - targetDistanceTicks * instrumentTickSize);

            string ocoId = "PSBE7_" + Guid.NewGuid().ToString("N");
            AddOwnedOcoId(ocoId);
            activeOcoId = ocoId;
            managedSide = side;
            isManagingPosition = true;

            try
            {
                Order stopOrder = Account.CreateOrder(
                    Instrument,
                    exitAction,
                    OrderType.StopMarket,
                    OrderEntry.Automated,
                    TimeInForce.Day,
                    quantity,
                    0,
                    stopPrice,
                    ocoId,
                    stopOrderName,
                    Core.Globals.MaxDate,
                    null);

                Order targetOrder = Account.CreateOrder(
                    Instrument,
                    exitAction,
                    OrderType.Limit,
                    OrderEntry.Automated,
                    TimeInForce.Day,
                    quantity,
                    targetPrice,
                    0,
                    ocoId,
                    targetOrderName,
                    Core.Globals.MaxDate,
                    null);

                Account.Submit(new Order[] { stopOrder, targetOrder });

                Print(string.Format(
                    "[初始 bracket 已提交] OCO={0} | 方向={1} | 数量={2} | SL={3} ({4} ticks / 金额预算 {5:F2}) | TP={6} ({7} ticks / 金额目标 {8:F2})",
                    ocoId, side, quantity, stopPrice, stopDistanceTicks, StopLossRiskAmount,
                    targetPrice, targetDistanceTicks, TakeProfitTargetAmount));
            }
            catch (Exception ex)
            {
                Print("[严重风险] 初始自动止损止盈提交失败，当前仓位可能没有完整保护单：" + ex);
            }
        }

        private void SynchronizeOwnedBracketQuantity(string ocoId, MarketPosition side, int positionQuantity)
        {
            if (string.IsNullOrEmpty(ocoId) || positionQuantity <= 0 || Account == null)
                return;

            List<Order> bracketOrders = GetActiveOrdersForOco(ocoId);
            if (bracketOrders.Count == 0)
            {
                Print("[保护单警告] 本实例当前 OCO 没有活动订单；不会自动重建，也不会改变价格。");
                return;
            }

            foreach (Order order in bracketOrders)
            {
                if (!IsCorrectExitOrderForSide(order, side))
                    continue;

                // 只有可安全改单的状态才提交数量修改。
                // Submitted / ChangePending / ChangeSubmitted 等状态等待 OrderUpdate 后再检查。
                if (order.OrderState != OrderState.Working &&
                    order.OrderState != OrderState.Accepted &&
                    order.OrderState != OrderState.PartFilled)
                    continue;

                // Quantity 为订单总量，Filled 为已成交量。
                // 目标总量 = 已成交量 + 当前剩余账户持仓量。
                int desiredTotalQuantity = Math.Max(0, order.Filled) + positionQuantity;

                if (order.Quantity == desiredTotalQuantity)
                    continue;

                try
                {
                    // 只提交数量字段。绝不写 StopPriceChanged 或 LimitPriceChanged。
                    order.QuantityChanged = desiredTotalQuantity;
                    Account.Change(new Order[] { order });

                    Print(string.Format(
                        "[数量改单已提交] {0} | 当前总量={1} | 目标总量={2} | 已成交={3} | 保留当前价格",
                        order.Name, order.Quantity, desiredTotalQuantity, order.Filled));
                }
                catch (Exception ex)
                {
                    Print(string.Format(
                        "[数量改单失败] {0} | 目标总量={1} | {2}",
                        order.Name, desiredTotalQuantity, ex.Message));
                }
            }
        }

        private void CancelAllOwnedBracketOrders()
        {
            if (Account == null)
                return;

            List<Order> ordersToCancel = new List<Order>();

            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOwnedOrder(order))
                    continue;

                if (IsTerminalOrderState(order.OrderState) ||
                    order.OrderState == OrderState.CancelPending ||
                    order.OrderState == OrderState.CancelSubmitted)
                    continue;

                if (IsCancelableOrderState(order.OrderState))
                    ordersToCancel.Add(order);
            }

            if (ordersToCancel.Count == 0)
                return;

            try
            {
                Account.Cancel(ordersToCancel.ToArray());
                Print(string.Format("[自动订单撤单已提交] 数量={0}", ordersToCancel.Count));
            }
            catch (Exception ex)
            {
                Print("[自动订单撤单失败] " + ex);
            }
        }

        private bool HasActiveOwnedBracketOrders()
        {
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (IsOwnedOrder(order) && IsActiveOrPendingOrderState(order.OrderState))
                    return true;
            }

            return false;
        }

        private List<Order> GetActiveOrdersForOco(string ocoId)
        {
            List<Order> result = new List<Order>();
            if (string.IsNullOrEmpty(ocoId))
                return result;

            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOwnedOrder(order) || order.Oco != ocoId)
                    continue;

                if (IsActiveOrPendingOrderState(order.OrderState))
                    result.Add(order);
            }

            return result;
        }

        private List<Order> GetAccountOrdersSnapshot()
        {
            List<Order> result = new List<Order>();
            if (Account == null)
                return result;

            lock (Account.Orders)
            {
                foreach (Order order in Account.Orders)
                    result.Add(order);
            }

            return result;
        }

        private bool IsOwnedOrder(Order order)
        {
            if (order == null || order.Instrument == null ||
                order.Instrument.FullName != Instrument.FullName ||
                string.IsNullOrEmpty(order.Oco) ||
                string.IsNullOrEmpty(stopOrderName) ||
                string.IsNullOrEmpty(targetOrderName))
                return false;

            // 必须同时满足：当前实例生成的专属订单名称 + 当前实例创建的 OCO ID。
            // 因此旧版本订单、手动订单和其他实例的订单都不会被接管。
            if (order.Name != stopOrderName && order.Name != targetOrderName)
                return false;

            lock (syncLock)
            {
                return ownedOcoIds.Contains(order.Oco);
            }
        }

        private void AddOwnedOcoId(string ocoId)
        {
            if (string.IsNullOrEmpty(ocoId))
                return;

            lock (syncLock)
            {
                ownedOcoIds.Add(ocoId);
            }
        }

        private bool IsCorrectExitOrderForSide(Order order, MarketPosition side)
        {
            if (order == null)
                return false;

            if (side == MarketPosition.Long)
            {
                if (order.OrderAction != OrderAction.Sell)
                    return false;
            }
            else if (side == MarketPosition.Short)
            {
                if (order.OrderAction != OrderAction.BuyToCover)
                    return false;
            }
            else
            {
                return false;
            }

            bool isStop = order.Name == stopOrderName &&
                          (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit);
            bool isTarget = order.Name == targetOrderName &&
                            (order.OrderType == OrderType.Limit || order.OrderType == OrderType.StopLimit);

            return isStop || isTarget;
        }

        private bool IsCancelableOrderState(OrderState state)
        {
            return state == OrderState.Initialized ||
                   state == OrderState.Submitted ||
                   state == OrderState.Accepted ||
                   state == OrderState.Working ||
                   state == OrderState.TriggerPending ||
                   state == OrderState.PartFilled ||
                   state == OrderState.ChangePending ||
                   state == OrderState.ChangeSubmitted;
        }

        private bool IsActiveOrPendingOrderState(OrderState state)
        {
            return IsCancelableOrderState(state) ||
                   state == OrderState.CancelPending ||
                   state == OrderState.CancelSubmitted;
        }

        private bool IsTerminalOrderState(OrderState state)
        {
            return state == OrderState.Cancelled ||
                   state == OrderState.Filled ||
                   state == OrderState.Rejected;
        }


        // 一键推保本：只移动本策略当前实例创建的止损单。
        // 不修改止盈单，不修改订单数量，也不触碰任何手动订单。
        private void MoveStopToBreakeven()
        {
            if (State != State.Realtime || Account == null)
            {
                Print("[BE] 策略未处于实时状态或账户不可用，无法推保本。");
                return;
            }

            if (!isManagingPosition || string.IsNullOrEmpty(activeOcoId))
            {
                Print("[BE] 当前没有由本实例管理的持仓，跳过推保本。");
                return;
            }

            MarketPosition currentSide;
            int currentQuantity;
            double averagePrice;
            ReadAccountPosition(out currentSide, out currentQuantity, out averagePrice);

            if (currentSide == MarketPosition.Flat || currentQuantity <= 0)
            {
                Print("[BE] 当前账户已空仓，跳过推保本。");
                return;
            }

            if (currentSide != managedSide)
            {
                Print(string.Format("[BE] 账户方向 {0} 与本实例管理方向 {1} 不一致，拒绝修改订单。",
                    currentSide, managedSide));
                return;
            }

            double offset = BreakevenOffsetTicks * TickSize;
            double targetStopPrice = currentSide == MarketPosition.Long
                ? Instrument.MasterInstrument.RoundToTickSize(averagePrice + offset)
                : Instrument.MasterInstrument.RoundToTickSize(averagePrice - offset);

            // 推保本前先检查实时 Bid/Ask，避免把止损移动到市场价错误的一侧。
            // 仍无法消除读取行情后到交易所处理前的瞬时价格变化风险。
            double marketPrice = currentSide == MarketPosition.Long ? GetCurrentBid() : GetCurrentAsk();
            if (marketPrice <= 0 || double.IsNaN(marketPrice) || double.IsInfinity(marketPrice))
            {
                Print("[BE] 无法取得有效的实时 Bid/Ask，未提交止损改单。");
                return;
            }

            if (currentSide == MarketPosition.Long && targetStopPrice >= marketPrice)
            {
                Print(string.Format("[BE] 推保本取消：目标止损 {0} 必须低于当前 Bid {1}。",
                    targetStopPrice, marketPrice));
                return;
            }

            if (currentSide == MarketPosition.Short && targetStopPrice <= marketPrice)
            {
                Print(string.Format("[BE] 推保本取消：目标止损 {0} 必须高于当前 Ask {1}。",
                    targetStopPrice, marketPrice));
                return;
            }

            List<Order> stopsToMove = new List<Order>();
            bool foundOwnedStop = false;
            bool foundStopInPendingState = false;

            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOwnedOrder(order) || order.Oco != activeOcoId)
                    continue;

                // 只允许修改当前实例创建的止损腿；不处理止盈腿或手动止损单。
                if (order.Name != stopOrderName || !IsCorrectExitOrderForSide(order, currentSide))
                    continue;

                if (order.OrderType != OrderType.StopMarket && order.OrderType != OrderType.StopLimit)
                    continue;

                foundOwnedStop = true;

                if (order.OrderState != OrderState.Working &&
                    order.OrderState != OrderState.Accepted &&
                    order.OrderState != OrderState.PartFilled)
                {
                    foundStopInPendingState = true;
                    continue;
                }

                // 保本按钮只允许改善止损，不允许把已经更有利的止损往回放宽。
                if (currentSide == MarketPosition.Long && targetStopPrice <= order.StopPrice)
                {
                    Print(string.Format("[BE] 当前止损 {0} 已不低于目标价 {1}，不向下放宽。",
                        order.StopPrice, targetStopPrice));
                    continue;
                }

                if (currentSide == MarketPosition.Short && targetStopPrice >= order.StopPrice)
                {
                    Print(string.Format("[BE] 当前止损 {0} 已不高于目标价 {1}，不向上放宽。",
                        order.StopPrice, targetStopPrice));
                    continue;
                }

                order.StopPriceChanged = targetStopPrice;
                stopsToMove.Add(order);
            }

            if (stopsToMove.Count == 0)
            {
                if (foundStopInPendingState)
                    Print("[BE] 本实例止损单正在提交、改单或撤单过程中；请等待订单状态确认后再试。");
                else if (!foundOwnedStop)
                    Print("[BE] 没有找到本实例当前 OCO 的活动止损单；未修改任何订单。");
                else
                    Print("[BE] 当前止损已经处于目标价或更有利的位置，无需移动。");
                return;
            }

            try
            {
                // 这里只设置 StopPriceChanged；不设置 QuantityChanged 或 LimitPriceChanged。
                Account.Change(stopsToMove.ToArray());
                Print(string.Format(
                    "[BE改单已提交] 本实例止损单数量={0} | 目标止损价={1} | 偏移={2} ticks。等待账户确认。",
                    stopsToMove.Count, targetStopPrice, BreakevenOffsetTicks));
            }
            catch (Exception ex)
            {
                Print("[BE改单提交失败] " + ex);
            }
        }

        private void CreateBEButton()
        {
            if (beButton != null || ChartControl == null)
                return;

            beButton = new Button
            {
                Content = "Move to BE",
                Width = 95,
                Height = 26,
                Background = Brushes.DarkSlateBlue,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(12, 40, 0, 0),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            beButton.Click += OnBEButtonClick;

            chartGrid = ChartControl.Parent as Grid;
            if (chartGrid != null)
            {
                chartGrid.Children.Add(beButton);
            }
            else
            {
                Print("[BE按钮] 未能找到图表父级 Grid，按钮未添加。");
                beButton = null;
            }
        }

        private void RemoveBEButton()
        {
            if (beButton != null)
            {
                beButton.Click -= OnBEButtonClick;
                if (chartGrid != null && chartGrid.Children.Contains(beButton))
                    chartGrid.Children.Remove(beButton);

                beButton = null;
            }

            chartGrid = null;
        }


        private void OnBEButtonClick(object sender, RoutedEventArgs e)
        {
            MoveStopToBreakeven();
        }

    }
}
