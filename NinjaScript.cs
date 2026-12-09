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
        private MarketPosition lastMarketPosition = MarketPosition.Flat;
        private bool accountEventsSubscribed;
        private readonly object syncLock = new object();
        private bool isSyncing;
        private bool syncPending;

        // 记录最近一次被账户确认的 bracket 价格。
        // 数量同步或某一条保护腿需要补建时，优先沿用这些价格，避免覆盖用户手动调整。
        private double? rememberedStopPrice;
        private double? rememberedTargetPrice;

        [NinjaScriptProperty]
        [Range(1, 500)]
        [Display(Name = "默认止损 (Ticks)", Description = "开仓时自动挂出的止损距离 (NQ 1点=4 Ticks)", Order = 1, GroupName = "风控参数")]
        public int StopLossTicks { get; set; }

        [NinjaScriptProperty]
        [Range(1, 1000)]
        [Display(Name = "默认止盈 (Ticks)", Description = "开仓时自动挂出的止盈距离 (NQ 1点=4 Ticks)", Order = 2, GroupName = "风控参数")]
        public int TakeProfitTicks { get; set; }

        [NinjaScriptProperty]
        [Range(0, 50)]
        [Display(Name = "保本偏移 (Ticks)", Description = "0=纯均价，2=均价上方锁2个Tick覆盖手续费", Order = 3, GroupName = "风控参数")]
        public int BreakevenOffsetTicks { get; set; }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "自动挂止盈止损 + 加减仓同步手数 + 平仓撤单 + 一键保本";
                Name = "PositionSyncAndBE";
                Calculate = Calculate.OnEachTick;
                IsOverlay = true;
                StopLossTicks = 40;       // NQ 默认 10 点止损
                TakeProfitTicks = 80;     // NQ 默认 20 点止盈
                BreakevenOffsetTicks = 2; // 默认保本锁 2 Ticks
            }
            else if (State == State.Realtime)
            {
                // 必须订阅账户事件，否则手动成交后不会触发持仓同步。
                if (Account != null && !accountEventsSubscribed)
                {
                    Account.ExecutionUpdate += OnExecutionUpdateHandler;
                    Account.PositionUpdate += OnAccountPositionUpdate;
                    Account.OrderUpdate += OnAccountOrderUpdate;
                    accountEventsSubscribed = true;
                }

                Print(string.Format("[启动成功] 正在监控账户: {0} | 合约: {1}", Account.Name, Instrument.FullName));
                if (ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(() => CreateBEButton());

                // 策略启动时若账户已有持仓，也立即检查并补齐 bracket。
                SyncBracketsWithRealPosition();
            }
            else if (State == State.Terminated)
            {
                if (Account != null && accountEventsSubscribed)
                {
                    Account.ExecutionUpdate -= OnExecutionUpdateHandler;
                    Account.PositionUpdate -= OnAccountPositionUpdate;
                    Account.OrderUpdate -= OnAccountOrderUpdate;
                    accountEventsSubscribed = false;
                }

                if (ChartControl != null)
                    ChartControl.Dispatcher.InvokeAsync(() => RemoveBEButton());
            }
        }

        private void OnExecutionUpdateHandler(object sender, ExecutionEventArgs e)
		{
		    if (State != State.Realtime) return;
            if (e.Execution == null || e.Execution.Instrument == null || e.Execution.Order == null) return;
            if (e.Execution.Instrument.FullName != Instrument.FullName) return;
		
		    Print(string.Format("[成交回调] 合约={0} | 成交方向={1} | 成交量={2} | 成交价={3}",
		        e.Execution.Instrument.FullName, e.Execution.Order.OrderAction, e.Execution.Quantity, e.Execution.Price));
		
            // 不在成交回调中同步 bracket。
            // Account.ExecutionUpdate 可能先于 PositionUpdate 到达，
            // 此时账户持仓仍可能是旧值；若刚好有一条 OCO 腿已成交，
            // 这里会误以为持仓还在并重新创建已越过触发价的止损单。
		}
		
        // 当自动 bracket 从 Submitted/Initialized 转为可改单状态时，
        // 再读取一次账户当前真实持仓，确保部分成交期间创建的小数量订单会被扩展到完整持仓数量。
        private void OnAccountOrderUpdate(object sender, OrderEventArgs e)
        {
            if (State != State.Realtime || e == null || e.Order == null || e.Order.Instrument == null)
                return;
            if (e.Order.Instrument.FullName != Instrument.FullName)
                return;
            if (e.Order.Name != "AutoSL" && e.Order.Name != "AutoTP")
                return;

            Print(string.Format("[Bracket订单状态] 名称={0} 状态={1} 数量={2} 已成交={3} Stop={4} Limit={5}",
                e.Order.Name, e.OrderState, e.Order.Quantity, e.Order.Filled,
                e.Order.StopPrice, e.Order.LimitPrice));

            // 只有账户确认了新价格/数量后，才更新记忆值。
            // ChangePending / ChangeSubmitted 期间的价格仍可能是旧值，不作为最终价格记录。
            if (e.OrderState == OrderState.Working ||
                e.OrderState == OrderState.Accepted ||
                e.OrderState == OrderState.PartFilled)
            {
                RememberConfirmedBracketPrice(e.Order);
                SyncBracketsWithRealPosition();
            }
        }

		private void OnAccountPositionUpdate(object sender, PositionEventArgs e)
		{
		    if (State != State.Realtime) return;
		    if (e.Position == null || e.Position.Instrument == null) return;
		    if (e.Position.Instrument.FullName != Instrument.FullName) return;
		
            Print(string.Format("[持仓回调] 合约={0} | 方向={1} | 事件手数={2} | Position对象手数={3} | 均价={4}",
                e.Position.Instrument.FullName, e.MarketPosition, e.Quantity,
                e.Position.Quantity, e.AveragePrice));

            // 使用事件参数携带的最新持仓快照，不再重新读取可能尚未刷新的 Account.Positions。
            SyncBracketsWithPosition(e.MarketPosition, e.AveragePrice, Math.Abs(e.Quantity));
		}
		
        // 策略启动时读取一次当前账户持仓；后续实时更新使用 PositionUpdate 事件快照。
        private void SyncBracketsWithRealPosition()
        {
            if (State != State.Realtime || Account == null)
                return;

            foreach (Position p in Account.Positions)
            {
                if (p.Instrument != null && p.Instrument.FullName == Instrument.FullName)
                {
                    Print(string.Format("[账户持仓快照] 方向={0} 数量={1} 均价={2}",
                        p.MarketPosition, Math.Abs(p.Quantity), p.AveragePrice));
                    SyncBracketsWithPosition(p.MarketPosition, p.AveragePrice, Math.Abs(p.Quantity));
                    return;
                }
            }

            SyncBracketsWithPosition(MarketPosition.Flat, 0, 0);
        }

        private void SyncBracketsWithPosition(MarketPosition currentSide, double avgPrice, int targetQty)
        {
            if (State != State.Realtime || Account == null)
                return;

            lock (syncLock)
            {
                if (isSyncing)
                {
                    // 不丢弃同步请求：订单 Submit/Change 过程中可能同步触发账户事件。
                    // 当前同步结束后，会重新读取 Account.Positions 再处理一次。
                    syncPending = true;
                    return;
                }
                isSyncing = true;
            }

            try
            {
                SyncBracketsCore(currentSide, avgPrice, targetQty);
            }
            catch (Exception ex)
            {
                Print("[持仓同步异常] " + ex);
            }
            finally
            {
                bool runAgain;
                lock (syncLock)
                {
                    isSyncing = false;
                    runAgain = syncPending;
                    syncPending = false;
                }

                if (runAgain && State == State.Realtime)
                    SyncBracketsWithRealPosition();
            }
        }

        private void SyncBracketsCore(MarketPosition currentSide, double avgPrice, int targetQty)
        {
            if (currentSide == MarketPosition.Flat || targetQty == 0)
            {
                lastMarketPosition = MarketPosition.Flat;
                CancelAutoBracketOrders();
                return;
            }

            if (lastMarketPosition == MarketPosition.Flat || lastMarketPosition != currentSide)
            {
                // 新的一笔持仓周期/反向持仓使用新的默认价格，不继承上一笔交易的手动价格。
                rememberedStopPrice = null;
                rememberedTargetPrice = null;
                lastMarketPosition = currentSide;
                EnsureBracketOrders(currentSide, avgPrice, targetQty);
                return;
            }

            // 加减仓时只修改本脚本创建的 bracket，避免误改其他手动平仓单。
            // Submitted/Initialized 阶段通常尚不可安全改单，因此等 OrderUpdate 进入
            // Accepted/Working 后由 OnAccountOrderUpdate 再次读取真实持仓并补做数量同步。
            List<Order> ordersToModify = new List<Order>();
            foreach (Order order in Account.Orders)
            {
                if (order.Instrument == null || order.Instrument.FullName != Instrument.FullName)
                    continue;
                if (order.Name != "AutoSL" && order.Name != "AutoTP")
                    continue;
                if (order.OrderState != OrderState.Working &&
                    order.OrderState != OrderState.Accepted &&
                    order.OrderState != OrderState.PartFilled)
                    continue;

                if (order.Quantity != targetQty)
                {
                    // 账户级 Account.Change 使用 Order 上的 *Changed 字段。
                    // 数量同步时，把价格 Changed 字段也显式设为当前已确认价格，
                    // 避免改单请求夹带旧的/残留的价格值，覆盖用户在 ChartTrader 手动修改的价格。
                    if (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit)
                    {
                        if (order.StopPrice > 0)
                            order.StopPriceChanged = order.StopPrice;
                    }

                    if (order.OrderType == OrderType.Limit || order.OrderType == OrderType.StopLimit)
                    {
                        if (order.LimitPrice > 0)
                            order.LimitPriceChanged = order.LimitPrice;
                    }

                    order.QuantityChanged = targetQty;
                    Print(string.Format("[数量改单请求] 名称={0} 数量 {1}->{2} 保留 Stop={3} Limit={4}",
                        order.Name, order.Quantity, targetQty, order.StopPrice, order.LimitPrice));
                    ordersToModify.Add(order);
                }
            }

            if (ordersToModify.Count > 0)
            {
                Account.Change(ordersToModify.ToArray());
                Print(string.Format("[同步手数] 已提交 {0} 张 bracket 数量改单，目标数量={1}；价格字段按当前订单价格保留，等待 OrderUpdate 确认。",
                    ordersToModify.Count, targetQty));
            }

            EnsureBracketOrders(currentSide, avgPrice, targetQty);
        }

        private bool IsActiveOrder(Order order)
        {
            return order != null &&
                (order.OrderState == OrderState.Working ||
                 order.OrderState == OrderState.Accepted ||
                 order.OrderState == OrderState.Initialized ||
                 order.OrderState == OrderState.Submitted ||
                 order.OrderState == OrderState.TriggerPending ||
                 order.OrderState == OrderState.PartFilled ||
                 order.OrderState == OrderState.ChangePending ||
                 order.OrderState == OrderState.ChangeSubmitted ||
                 order.OrderState == OrderState.CancelPending ||
                 order.OrderState == OrderState.CancelSubmitted);
        }

        private Order FindActiveBracket(string orderName)
        {
            foreach (Order order in Account.Orders)
            {
                if (order.Instrument == null || order.Instrument.FullName != Instrument.FullName)
                    continue;
                if (order.Name == orderName && IsActiveOrder(order))
                    return order;
            }
            return null;
        }

        private void EnsureBracketOrders(MarketPosition marketPosition, double avgPrice, int qty)
        {
            Order existingStop = FindActiveBracket("AutoSL");
            Order existingTarget = FindActiveBracket("AutoTP");

            // 启动策略或持仓更新时，先从现存订单读取实际价格。
            // 这样即使策略重载，也不会仅因本地缓存为空就把已有手动价格改回默认值。
            if (existingStop != null)
                RememberConfirmedBracketPrice(existingStop);
            if (existingTarget != null)
                RememberConfirmedBracketPrice(existingTarget);

            if (existingStop != null && existingTarget != null)
                return;

            // 任一腿处于撤单/改单过程中时，不要立刻补单；否则可能与 OCO 撤单竞态，
            // 产生重复止损单，甚至把已经越过触发价的 StopMarket 再次送往交易所。
            if ((existingStop != null && (existingStop.OrderState == OrderState.CancelPending ||
                                         existingStop.OrderState == OrderState.CancelSubmitted ||
                                         existingStop.OrderState == OrderState.ChangePending ||
                                         existingStop.OrderState == OrderState.ChangeSubmitted)) ||
                (existingTarget != null && (existingTarget.OrderState == OrderState.CancelPending ||
                                           existingTarget.OrderState == OrderState.CancelSubmitted ||
                                           existingTarget.OrderState == OrderState.ChangePending ||
                                           existingTarget.OrderState == OrderState.ChangeSubmitted)))
            {
                Print("[Bracket] 订单正在撤销/修改，暂不重复补单");
                return;
            }

            string oco = existingStop != null ? existingStop.Oco :
                         existingTarget != null ? existingTarget.Oco :
                         Guid.NewGuid().ToString("N");

            PlaceInitialBrackets(marketPosition, avgPrice, qty,
                existingStop == null, existingTarget == null, oco);
        }

        // 只记录已被账户确认的价格，不使用 ChangePending/ChangeSubmitted 阶段的临时值。
        private void RememberConfirmedBracketPrice(Order order)
        {
            if (order == null || order.Instrument == null ||
                order.Instrument.FullName != Instrument.FullName)
                return;

            if (order.Name == "AutoSL" &&
                (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit) &&
                order.StopPrice > 0)
            {
                rememberedStopPrice = order.StopPrice;
                Print(string.Format("[价格记忆] 已确认 AutoSL StopPrice={0}", rememberedStopPrice.Value));
            }
            else if (order.Name == "AutoTP" &&
                     (order.OrderType == OrderType.Limit || order.OrderType == OrderType.StopLimit) &&
                     order.LimitPrice > 0)
            {
                rememberedTargetPrice = order.LimitPrice;
                Print(string.Format("[价格记忆] 已确认 AutoTP LimitPrice={0}", rememberedTargetPrice.Value));
            }
        }

        // 自动挂出初始止盈止损；补建缺失保护腿时，沿用最后一次账户确认的价格。
        private void PlaceInitialBrackets(MarketPosition marketPosition, double avgPrice,
            int qty, bool createStop, bool createTarget, string oco)
        {
            OrderAction exitAction = marketPosition == MarketPosition.Long
                ? OrderAction.Sell : OrderAction.BuyToCover;

            double defaultSlPrice = marketPosition == MarketPosition.Long
                ? Instrument.MasterInstrument.RoundToTickSize(avgPrice - StopLossTicks * TickSize)
                : Instrument.MasterInstrument.RoundToTickSize(avgPrice + StopLossTicks * TickSize);

            double defaultTpPrice = marketPosition == MarketPosition.Long
                ? Instrument.MasterInstrument.RoundToTickSize(avgPrice + TakeProfitTicks * TickSize)
                : Instrument.MasterInstrument.RoundToTickSize(avgPrice - TakeProfitTicks * TickSize);

            double slPrice = rememberedStopPrice.HasValue ? rememberedStopPrice.Value : defaultSlPrice;
            double tpPrice = rememberedTargetPrice.HasValue ? rememberedTargetPrice.Value : defaultTpPrice;

            if (createStop)
                rememberedStopPrice = slPrice;
            if (createTarget)
                rememberedTargetPrice = tpPrice;

            List<Order> ordersToSubmit = new List<Order>();
            Print(string.Format("[Bracket] 方向={0} 手数={1} 均价={2} SL={3} TP={4}",
                marketPosition, qty, avgPrice, slPrice, tpPrice));

            if (createStop)
            {
                ordersToSubmit.Add(Account.CreateOrder(
                    Instrument, exitAction, OrderType.StopMarket, OrderEntry.Automated,
                    TimeInForce.Day, qty, 0, slPrice, oco, "AutoSL",
                    Core.Globals.MaxDate, null));
            }

            if (createTarget)
            {
                ordersToSubmit.Add(Account.CreateOrder(
                    Instrument, exitAction, OrderType.Limit, OrderEntry.Automated,
                    TimeInForce.Day, qty, tpPrice, 0, oco, "AutoTP",
                    Core.Globals.MaxDate, null));
            }

            if (ordersToSubmit.Count > 0)
            {
                Account.Submit(ordersToSubmit.ToArray());
                Print(string.Format("[Bracket] 已提交 {0} 张止盈止损单", ordersToSubmit.Count));
            }
        }

        // 平仓后清理剩余挂单
        private void CancelAutoBracketOrders()
        {
            List<Order> ordersToCancel = new List<Order>();
            foreach (Order order in Account.Orders)
            {
                if (order.Instrument == null || order.Instrument.FullName != Instrument.FullName)
                    continue;
                if (order.Name != "AutoSL" && order.Name != "AutoTP")
                    continue;
                if (order.OrderState == OrderState.Working ||
                    order.OrderState == OrderState.Accepted ||
                    order.OrderState == OrderState.Submitted ||
                    order.OrderState == OrderState.PartFilled ||
                    order.OrderState == OrderState.TriggerPending)
                    ordersToCancel.Add(order);
            }

            if (ordersToCancel.Count > 0)
            {
                Account.Cancel(ordersToCancel.ToArray());
                Print(string.Format("[清理] 已提交撤销 {0} 张自动 bracket 单", ordersToCancel.Count));
            }
        }

        // 一键推保本
        private void MoveStopToBreakeven()
		{
		    Position currentPos = null;
		    foreach (Position p in Account.Positions)
		    {
		        if (p.Instrument != null && p.Instrument.FullName == Instrument.FullName)
		        {
		            currentPos = p;
		            break;
		        }
		    }
		
		    if (currentPos == null || currentPos.MarketPosition == MarketPosition.Flat)
		    {
		        Print("[BE] 当前无持仓，跳过推保本");
		        return;
		    }
		
		    double avgPrice = currentPos.AveragePrice;
		    double offset = BreakevenOffsetTicks * TickSize;
		    double targetStopPrice = currentPos.MarketPosition == MarketPosition.Long
		        ? Instrument.MasterInstrument.RoundToTickSize(avgPrice + offset)
		        : Instrument.MasterInstrument.RoundToTickSize(avgPrice - offset);
		
		    List<Order> stopsToMove = new List<Order>();
		
		    foreach (Order order in Account.Orders)
		    {
		        if (order.Instrument == null || order.Instrument.FullName != Instrument.FullName) continue;
		        if (order.OrderState != OrderState.Working && order.OrderState != OrderState.Accepted) continue;
		
		        bool isClosingOrder = (currentPos.MarketPosition == MarketPosition.Long && (order.OrderAction == OrderAction.Sell || order.OrderAction == OrderAction.SellShort))
		                           || (currentPos.MarketPosition == MarketPosition.Short && (order.OrderAction == OrderAction.Buy || order.OrderAction == OrderAction.BuyToCover));
		
		        if (!isClosingOrder) continue;
		
		        if (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit)
		        {
		            order.StopPriceChanged = targetStopPrice;
		            stopsToMove.Add(order);
		        }
		    }
		
		    if (stopsToMove.Count > 0)
		    {
		        Account.Change(stopsToMove.ToArray());
		        Print(string.Format("[BE] 已提交 {0} 张止损单移动至 {1}", stopsToMove.Count, targetStopPrice));
		    }
		    else
		    {
		        Print("[BE] 未找到可移动的 Working 止损挂单");
		    }
		}

        private void CreateBEButton()
        {
            if (beButton != null) return;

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

            beButton.Click += (s, e) => MoveStopToBreakeven();

            chartGrid = ChartControl.Parent as Grid;
            if (chartGrid != null)
            {
                chartGrid.Children.Add(beButton);
            }
        }

        private void RemoveBEButton()
        {
            if (beButton != null && chartGrid != null)
            {
                chartGrid.Children.Remove(beButton);
                beButton = null;
            }
        }
    }
}
