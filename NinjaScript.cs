#region Using declarations
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Input;
using System.Xml.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

// Position Manager AddOn  ---  v13.13
//
// 设计原则（与 PositionSyncAndBE 一致，并把"保护"做到底）：
//   A. 只有"从确认空仓 -> 新开仓"才计算一次初始 SL/TP。同一个持仓周期内，
//      永远不会再用开仓均价重新计算保护价格 —— 这是"止损回到 A"的结构性根治。
//   B. 数量同步只改数量，并且显式把"当前已确认价格"一起写进改单请求，
//      绝不让经纪商拿它自己的旧值重建订单。
//   C. 价格来源只有两个：实盘订单对象(Account.Orders / OrderUpdate) 与
//      "已被确认的记忆价"。记忆价永远以实盘工作价为准更新。
//   D. 价格守护：数量改单后的 6 秒窗口内，若发现保护腿的工作价偏离了窗口前的
//      已确认价（典型原因：改单被旧价重建），立即纠正回来，最多 2 次。
//   E. 任何入口异常都被吞掉并写入日志，不会逃逸到 NinjaTrader 顶层触发错误弹窗。
//   F. 本实例只认自己的订单名（含实例 token），不修改、不撤销手动单与其他策略单。
//
// v13.2 相对 v13.1 的改动（TP1 成交后自动保本）：
//   1. TP1 单进入 Filled 后，自动把本实例止损推到保本（均价 ± BE Offset ticks）。
//   2. 不是立即执行：延迟 AutoBreakevenDelayMs（600ms）由看门狗触发，等 Account.Positions
//      跟上真实数量，避免在"仓位已平但快照仍是旧数量"的窗口里改止损。
//   3. 直接复用 MoveStopToBreakeven()，因此继承它的三道护栏：方向必须与受管方向一致、
//      必须有有效 Bid/Ask、目标价不得越过市价（否则会一挂就成交）。
//   4. TP1 一次吃掉整仓（数量=1 时）不会推保本：仓位已空，MoveStopToBreakeven 会拒绝执行。
//   5. 每个持仓周期只自动保本一次（autoBeDoneForCycle），周期重置时复位。
//
// v13.1 相对 v13 的改动（TP1 第一止盈 + 版本号机制）：
//   1. 版本号改为「主.次」格式：BuildTag = "v13.1"。此后每次修改递增次版本，
//      面板标题、启动日志、设置文件头三处同步变化，编译后即可确认加载的是最新构建。
//   2. Order Ticket 新增 TP1 Price 输入框（位于 Quantity 下方）：只填价格，
//      数量自动取 ceil(开仓数量 / 2) 并实时显示，无需输入。
//   3. TP1 用独立订单提交（OCO 留空），与常规 SL/TP 不同组：TP1 成交不会连带
//      撤销 SL/TP；常规 SL/TP 的建单、数量同步、补腿逻辑完全不受影响。
//   4. TP1 只在建仓时提交一次（建初始 bracket 时），不补单、不改价；未填价格或填 0
//      则不下单。下单成功后 UI 自动清空 TP1 输入框。
//   5. 安全约束：TP1 不得落在可立即成交的一侧；持仓减少时 TP1 数量只向下收敛，
//      避免成交后把手数打到反向。TP1 允许挂在自动止盈外侧（v13.3 起），
//      由"SL/TP 成交即撤 TP1"兜底，不让它变成反向开仓单。
//
// v13.3 相对 v13.2 的改动：
//   1. 允许 TP1 价格位于自动止盈之外，不再拒发（原规则：TP1 必须比自动止盈更靠近开仓价）。
//      代价是 SL/TP 先成交后 TP1 可能残留，故新增 CancelTp1AfterPositionClosed()：
//      SL/TP 成交且已吃干净仓位时，立即撤销 TP1（独立订单，OCO 不会连带撤）。
//   2. Move to BE 去掉"已更有利则跳过"的限制：面板按钮按字面意思执行，
//      即使当前止损比保本更有利，也会把它挪到保本，并在日志中提示"保护幅度变大"。
//   3. TP1 成交后的自动保本仍只在能收紧时动手（allowLoosen = false），
//      不会把用户已经拖到的更有利止损拉回保本。
//
// v13.4 相对 v13.3 的改动（按「下单数量」建仓）：
//   1. 建 bracket 的数量改用 ticket 的下单量，而不是建仓瞬间的已成交量。
//      原缺陷：3 手市价单先成交 2 手，程序按 2 手算 → 止损距离被稀释（$50 摊到 2 手 → 50 ticks
//      而非 33 ticks，补到 3 手后实际风险 $75）、TP1 只有 1 手而非 2 手。
//   2. 建仓单成交期间（最多 3 秒）暂停手数同步与 TP1 收敛，避免出现"先减后加"的改单抖动，
//      以及中间一瞬间保护量偏小。
//   3. 若最终成交少于下单量，保护腿数量由手数同步自动向下收敛（既有行为）。
//
// v13.5 相对 v13.4 的改动（入场单可观测性）：
//   1. ProcessOrderUpdate 不再静默丢弃入场单（PM{token}ENTRY###）：新增 HandleEntryOrderUpdate()，
//      只打「Filled / Rejected / Cancelled」，不打 Initialized/Submitted/Working，避免刷屏。
//   2. 入场单被拒或被撤且 Filled == 0 时，清掉 pendingEntryQuantity / pendingEntryOrder 并显式告警。
//      修掉的缺陷：建仓失败后残留的下单量会污染下一次建仓（1 手持仓被挂上 3 手的保护单）。
//   3. 不新增任何 CreateOrder / Submit / Cancel / Change 调用；SL、TP、TP1 的时序、数量、价格完全不变。
//
// v13.6 相对 v13.5 的改动（面板窗口位置记忆 + 启动恢复）：
//   1. 根因：NT8 的 workspace 只序列化它自己用窗口工厂创建的窗口（workspaces\My.xml 的
//      <NTWindows> 里只有 Chart 这类条目），AddOn 用代码 new 出来的 NTWindow 不在其中，
//      保存 workspace 不会记录它，重启也没有重建指令 —— 表现为"放好位置、保存、重启就没了"。
//   2. 窗口位置改由本 AddOn 自己持久化：Left/Top/Width/Height（用 RestoreBounds，最大化时
//      也能取到正常态边界）+ 最大化标志 + 上次是否开着，写进同一个 settings 文件。
//   3. 恢复时把标题栏夹回虚拟桌面范围：副屏被拔掉后旧坐标不会把窗口丢到屏幕外。
//   4. 启动后若上次退出时面板是开着的，则在 ControlCenter 创建后自动重建窗口（只判断一次）。
//   5. "已关闭"状态延迟 1.5 秒提交：NT8 退出时会关闭所有窗口，进程结束后该延迟任务不执行，
//      因此不会被误写成"上次没开着"。位置本身在拖动/缩放停止 500 ms 后即落盘，不依赖退出时机。
//   6. 不触碰订单逻辑：SL/TP/TP1 的建单、数量同步、补腿、价格守护完全不变。
//
// v13.7 相对 v13.6 的改动（全局关闭自动补腿）：
//   1. 新增常量 AutoRepairMissingLegsEnabled = false。保护腿（SL/TP）只在建仓时由
//      CreateInitialBracketOrders 创建一次；此后任何时点某条腿缺失都不再自动重建。
//   2. EnsureManagedBracketCoverage 仍做价格/状态登记（保留既有副作用），但 needStop /
//      needTarget 被强制为 false，不再 CreateOrder / Submit。日志只提示一次「[保护腿缺失]」。
//   3. 腿的缺失提示有静默窗口（ExitFillQuietMs = 2000ms）：退出腿 Filled 后立即进入终态，
//      期间不把"腿已终态"误报为"腿缺失"，平仓瞬间也绝不发起任何新单。
//   4. 消除 12-14 / 12-16 两次卡死的触发条件：平仓成交瞬间不再出现复用同一 OCO ID 的补腿单
//      与 NT8 的 OCO 联动撤单并发。
//   5. 其余逻辑不变：建仓创建两条腿（+TP1）、数量同步、Move to BE、TP1 自动保本、Flat All。
//
// v13.8 相对 v13.7 的改动（Move to BE 时刷新止盈的期望价）：
//   1. 缺陷：MoveStopToBreakeven 只设了 expectedStopPrice 就 ArmPriceGuard()，没刷新
//      expectedTargetPrice。该值还停留在建仓时的初始止盈价；若用户手动改过止盈价，
//      守护窗口（4 秒）内下一次 TP 订单事件（SL 改单的 ChangePending 快照等）会被
//      RunPriceGuard 判为"不一致"，把止盈价改回开仓旧价（19:27:40 事故）。
//   2. 修复：ArmPriceGuard 前用 FindOurLeg(targetOrderName, side) 的实盘 LimitPrice
//      刷新 expectedTargetPrice（无活动腿时退回 managedTargetPrice），守护只保护止损改单、
//      不再误伤手动修改的止盈价。
//   3. 不改动其它逻辑：Move to BE 的止损目标价、数量、守卫护栏全部不变。
//
// v13.9 相对 v13.8 的改动（面板信息增强：预计盈亏 / PnL / 选择器并排）：
//   1. 仓位行去掉 "Avg" 显示，改为 "方向 手数  |  PnL: 金额"：PnL 为按立刻平仓价计算的浮动盈亏
//      （Long 用 Bid / Short 用 Ask；空仓显示 $0；有持仓但行情未就绪显示 --）。
//   2. 订单信息每行末尾追加"该腿全部成交时的预计盈亏"：SL 通常为负（红），TP/TP1 为正（绿）；
//      金额 = 剩余手数 × (出场价-均价)/TickSize × 易手Tick价值，方向按当前持仓方向取符号。
//   3. 金额格式统一带 $、正数不加 + 号、最多两位小数并去尾零（$100 / -$37.5 / $0）。
//   4. 颜色：亏损=红、盈利=绿（用户明确指定，与红涨绿跌相反）；Tone 由符号决定。
//   5. 数值随仓位/订单价格变化即时刷新（现有快照链路）；PnL 额外随 Bid/Ask 刷新，
//      OnMarketDataUpdate 触发节流刷新（≤5 次/秒，仅持仓且面板已订阅时）。
//   6. Account 与 Instrument 选择器改为同一排两列（长说明移入 ToolTip），节省一行高度。
//   7. 不触碰任何订单逻辑：不新增 CreateOrder/Submit/Cancel/Change。
//
// v13.10 相对 v13.9 的改动（订单信息四列对齐）：
//   1. SL / TP / TP1 不再用 "A | B | C | D" 纯文本拼接（"SL"/"TP"/"TP1" 长度不同导致列错位），
//      改为固定 4 列 Grid：名称(状态) | Qty | 价格 | 预计盈亏。
//   2. 列宽 GridLength.Auto 按各行最宽内容自动确定：价格列与预计盈亏列右对齐，三行对齐成表。
//   3. 预计盈亏仍在第 4 列单独上色（亏损红 / 盈利绿 / 中性默认色）；无活动腿时仍回退到原单行提示文本。
//   4. 行/列控件在 BuildUi 时一次性创建（最多 3 行），每次快照只改 Text/Foreground/Visibility，
//      不重复创建控件；BracketLegSnapshot 新增 Name / QtyText / PriceText 三个分列字段。
//   5. 不触碰订单逻辑与快照数值口径。
//
// v13.11 相对 v13.10 的改动（TP1 手数从主止盈中分出，消除券商敞口超限）：
//   1. 背景：FundedNext Futures Flex $150K 的合约上限是 8 mini；Tradovate 按「敞口」计：
//      |持仓 + 所有活动挂单的签名手数|，OCO 的 SL、TP 各算一张。6 手多单 + SL 6 + TP 6 +
//      独立 TP1 3 算出来是 9 > 8 → TP1 被拒（Rule #5257），手动补 TP1 同样被拒。
//   2. 建仓时若确实会提交 TP1（有价格、通过护栏、CreateOrder 成功），主 TP 数量改为
//      plannedQuantity − tp1Quantity（6 手 → TP1 3 手 + 主 TP 3 手）。拆分后敞口 = |6−6−3−3| = 6。
//      未提交 TP1、或下单 1 手（主 TP 会被减到 0）时维持原样：主 TP = 全部数量。
//   3. SynchronizeOwnedBracketQuantity：主 TP 的期望剩余数量 = 持仓 − 活动 TP1 的剩余手数，
//      止损仍 = 持仓。TP1 被拒 / 被撤 / 全部成交后该值为 0，主 TP 自动补回全部持仓。
//      不能再用「TP = 持仓」：那会在建仓后第一拍就把主 TP 从 3 改回 6，等于撤销拆分。
//   4. CancelTp1AfterPositionClosed：拆分后主 TP 全部成交剩下的仓位正好等于 TP1 手数、
//      由 TP1 接手平掉，所以「TP 成交」不再撤销 TP1；改为只在止损腿 Filled（它恒等于持仓，
//      成交即吃干净整个仓位）时才撤销 TP1。
//   5. 其它逻辑不变：SL 数量同步、价格守护、TP1 自动保本、Move to BE、Flat All、TP1 只向下收敛。
//
// v13.12 相对 v13.11 的改动（修 TP1 成交瞬间主 TP 被错误从 3 改回 6）：
//   1. 缺陷（2026-12-31 00:13 实测）：TP1 的 Filled 事件先到（同一毫秒），此时 ReadPosition
//      仍返回成交前的仓位 6，而 TP1 剩余已归零 → 公式「主 TP = 持仓 − TP1 剩余」算出 6，
//      把刚分出 3 手的主 TP 又改回 6（日志：TP Qty 3->6 与 TP1 Filled 同毫秒）。
//      随后正确快照 (Long 3) 到来时 TP 已 ChangePending → Working(Qty 6)，且 1.5 秒重试间隔
//      内没有证据再改回；若价格先触 TP，会按 6 手卖出 3 手持仓 → 反手做空 3 手。
//   2. 修复：新增 ExitFillQuantitySyncQuietMs = 1000。退出腿（SL/TP/TP1）进入 Filled 后的
//      窗口内，SynchronizeOwnedBracketQuantity 只禁止把主 TP 的手数「调大」（调小照常，
//      止损同步不受影响）。等持仓快照落地后公式回到 3 = 3，不产生任何改单。
//   3. 其余逻辑不变：建仓拆分、TP1 被拒/被撤后主 TP 自动补回全量、TP 成交不撤 TP1 等。
//
// v13.13 相对 v13.12 的改动（修 TP1 部分成交误加大主 TP + SL 数量停在 5 导致反手）：
//   1. 缺陷（2026-12-31 00:44 实测，SellShort 6 手、TP1 3 手、主 TP 3 手、SL 6 手）：
//      ① TP1 PartFilled(Filled=1) 时 lastExitFillUtc 未更新（只认 Filled）→ v13.12 静默护栏不生效；
//         此刻 ReadPosition 还是旧仓位 6、TP1 剩余已变 2 → 主 TP 期望 = 6 − 2 = 4 → TP Qty 3->4。
//      ② TP1 剩余成交（仓位 5→3）后，SL 需 5→3、TP 需 4→3，但两次修正请求都落在
//         QuantitySyncRetryDelayMs（1500ms，距 33.832 那次改单仅 0.37~1.12 秒）内被跳过，
//         之后到 42.900 都没有新事件再触发同步 → SL 停在 5 手、TP 停在 4 手。
//      ③ SL(5 手) 触发只平掉 3 手持仓 → 反手 Long 2，程序按「方向反转」建了新的 Long 2 bracket。
//   2. 修复 a：退出腿 PartFilled 也写入 lastExitFillUtc（缺失提示 2 秒静默窗 + 数量防误调 1 秒窗都生效）。
//      自动保本仍只在 Filled 触发（TP1 必须完全成交才做 BE）。
//   3. 修复 b：ShouldAttemptQuantitySync 中「往下调」（desired < 当前挂单数量）不等 1.5 秒重试间隔，
//      立即提交 —— 调小是降低风险的收缩；调大仍受延迟与次数限制。
//   4. 其余逻辑不变。版本号 v13.12 → v13.13；NT8.md 新增第 19 节。
//
// v13 相对上一版的改动：
//   1. 删除面板上的 AUTO ORDER SAFETY（开关 + Resume 按钮）。手数同步恒定开启。
//   2. 新增 bracketIssuedForCurrentPosition 闸门：一个持仓周期只允许创建一次初始
//      保护单，杜绝"减仓后被当成新周期、按均价重算止损"。
//   3. 数量改单显式携带 StopPriceChanged / LimitPriceChanged（= 当前已确认价）。
//   4. 新增价格守护与回退纠正。
//   5. 去掉会卡死的全局熔断状态，改为纯限流 + 每单最多 3 次尝试。
namespace NinjaTrader.NinjaScript.AddOns
{
    public class PositionManagerAddOn : AddOnBase
    {
        public const string BuildTag = "v13.13";

        public static PositionManagerService Manager { get; private set; }

        private NTMenuItem newMenuItem;
        private NTMenuItem positionManagerMenuItem;
        private bool autoOpenHandled;
        private int autoOpenAttempts;

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name = "Position Manager AddOn";
                Description = "Account-level order manager: automatic SL/TP bracket, quantity sync without touching prices, Move to BE, Flat All.";
            }
            else if (State == State.Active)
            {
                PositionManagerWindow.ResetShutdownState();

                if (Manager == null)
                    Manager = new PositionManagerService();

                Manager.Log("[AddOn] Position Manager " + BuildTag + " 已启动。保护价格守护已启用；关闭面板不会停止账户监控。");
            }
            else if (State == State.Terminated)
            {
                PositionManagerWindow.NotifyShutdown();

                if (Manager != null)
                {
                    Manager.Dispose();
                    Manager = null;
                }
            }
        }

        protected override void OnWindowCreated(Window window)
        {
            ControlCenter controlCenter = window as ControlCenter;
            if (controlCenter == null)
                return;

            newMenuItem = controlCenter.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
            if (newMenuItem == null)
                return;

            positionManagerMenuItem = new NTMenuItem
            {
                Header = "Position Manager",
                Style = Application.Current.TryFindResource("MainMenuItem") as Style
            };

            newMenuItem.Items.Add(positionManagerMenuItem);
            positionManagerMenuItem.Click += OnPositionManagerMenuClick;

            // AddOn 窗口不进 NT8 的 workspace 存档，重启后必须由本程序自己恢复。
            TryAutoOpenPanel();
        }

        // 只在首个 ControlCenter 创建时判断一次。Manager 若尚未就绪则延后重试（上限 20 次），
        // 避免因 AddOn 激活与窗口创建的顺序差异而丢掉自动恢复。
        private void TryAutoOpenPanel()
        {
            if (autoOpenHandled)
                return;

            if (Manager == null)
            {
                if (autoOpenAttempts++ >= 20)
                    return;

                Core.Globals.RandomDispatcher.BeginInvoke(new Action(TryAutoOpenPanel), DispatcherPriority.ApplicationIdle);
                return;
            }

            autoOpenHandled = true;
            if (!PositionManagerWindow.ShouldReopen())
                return;

            Manager.Log("[AddOn] 上次退出时面板处于打开状态，正在恢复窗口。");
            Core.Globals.RandomDispatcher.BeginInvoke(new Action(() => PositionManagerWindow.OpenWindow()));
        }

        protected override void OnWindowDestroyed(Window window)
        {
            if (!(window is ControlCenter))
                return;

            if (positionManagerMenuItem != null)
            {
                positionManagerMenuItem.Click -= OnPositionManagerMenuClick;
                if (newMenuItem != null && newMenuItem.Items.Contains(positionManagerMenuItem))
                    newMenuItem.Items.Remove(positionManagerMenuItem);
            }

            positionManagerMenuItem = null;
            newMenuItem = null;
        }

        private void OnPositionManagerMenuClick(object sender, RoutedEventArgs e)
        {
            Core.Globals.RandomDispatcher.BeginInvoke(new Action(() => PositionManagerWindow.OpenWindow()));
        }
    }

    public class PositionManagerWindow : NTWindow
    {
        private static PositionManagerWindow currentWindow;
        private static DispatcherTimer closeCommitTimer;
        private static bool shutdownInProgress;

        // 「上次没开着」延迟提交：NT8 退出时会关闭所有窗口，而进程结束后该计时器不会执行，
        // 因此正常关机不会被误判成"用户把面板关掉了"。
        private const int CloseCommitDelayMs = 1500;

        // 拖动/缩放时按去抖合并落盘，位置不依赖退出时机（避免 Manager 先被 Dispose 导致丢写）。
        private const int PlacementSaveDebounceMs = 500;

        private DispatcherTimer placementSaveTimer;
        private bool restoreMaximized;
        private string lastPersistedPlacement;

        public static void OpenWindow()
        {
            CancelPendingCloseCommit();
            shutdownInProgress = false;

            if (currentWindow != null)
            {
                currentWindow.Activate();
                return;
            }

            PositionManagerWindow window = new PositionManagerWindow();
            currentWindow = window;
            window.Show();
            window.PersistPlacement(true, false);
        }

        // 启动时是否应自动恢复：只有"退出前是开着的"才恢复。
        public static bool ShouldReopen()
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return false;

            double left, top, width, height;
            bool maximized, wasOpen;
            manager.GetWindowPlacement(out left, out top, out width, out height, out maximized, out wasOpen);
            return wasOpen;
        }

        // NTWindow-derived AddOn windows require a public default constructor.
        public PositionManagerWindow()
        {
            Caption = "Position Manager  " + PositionManagerAddOn.BuildTag;
            Width = 470;
            Height = 800;
            MinWidth = 420;
            MinHeight = 620;

            ApplyPersistedPlacement();

            System.Windows.Controls.TabControl tabControl = new System.Windows.Controls.TabControl();
            tabControl.AddNTTabPage(new PositionManagerTab());
            Content = tabControl;

            Closed += OnWindowClosed;
            Loaded += OnWindowLoaded;
            LocationChanged += OnPlacementChanged;
            SizeChanged += OnPlacementChanged;
            StateChanged += OnPlacementChanged;
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            if (!restoreMaximized)
                return;

            restoreMaximized = false;
            WindowState = WindowState.Maximized;
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            if (currentWindow == this)
                currentWindow = null;

            if (placementSaveTimer != null)
            {
                placementSaveTimer.Stop();
                placementSaveTimer = null;
            }

            PersistPlacement(true, false);
            ScheduleCloseCommit();
        }

        private void OnPlacementChanged(object sender, EventArgs e)
        {
            if (placementSaveTimer == null)
            {
                placementSaveTimer = new DispatcherTimer(DispatcherPriority.Background);
                placementSaveTimer.Interval = TimeSpan.FromMilliseconds(PlacementSaveDebounceMs);
                placementSaveTimer.Tick += (s, args) =>
                {
                    placementSaveTimer.Stop();
                    PersistPlacement(true, true);
                };
            }

            placementSaveTimer.Stop();
            placementSaveTimer.Start();
        }

        private void ApplyPersistedPlacement()
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            double left, top, width, height;
            bool maximized, wasOpen;
            if (!manager.GetWindowPlacement(out left, out top, out width, out height, out maximized, out wasOpen))
                return;

            if (width < MinWidth)
                width = MinWidth;
            if (height < MinHeight)
                height = MinHeight;

            // 副屏被拔掉后旧坐标会落在桌面之外：把标题栏夹回虚拟桌面，保证仍然可以拖动。
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualTop = SystemParameters.VirtualScreenTop;
            double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            left = Math.Max(virtualLeft - width + 120, Math.Min(left, virtualRight - 120));
            top = Math.Max(virtualTop, Math.Min(top, virtualBottom - 40));

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
            Width = width;
            Height = height;

            if (maximized)
            {
                restoreMaximized = true;
                WindowState = WindowState.Maximized;
            }
        }

        // 只在数值真正变化时落盘并打一行日志：拖拽过程由 500 ms 去抖合并成一次。
        private void PersistPlacement(bool wasOpen, bool log)
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            try
            {
                Rect bounds = RestoreBounds;
                if (bounds.IsEmpty || double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top) ||
                    bounds.Width < 200 || bounds.Height < 200)
                {
                    if (log)
                        manager.Log("[窗口位置] 当前边界不可用，本次不保存（窗口可能尚未完成布局）。");
                    return;
                }

                // restoreMaximized 只在 Loaded 之前为真：Show() 后立刻保存时 WindowState
                // 可能还没被应用，用它兜住，避免把"最大化"误写成普通状态。
                bool maximized = WindowState == WindowState.Maximized || restoreMaximized;
                string signature = string.Format(CultureInfo.InvariantCulture, "{0:F0}|{1:F0}|{2:F0}|{3:F0}|{4}|{5}",
                    bounds.Left, bounds.Top, bounds.Width, bounds.Height, maximized, wasOpen);

                bool changed = !string.Equals(signature, lastPersistedPlacement, StringComparison.Ordinal);
                lastPersistedPlacement = signature;

                manager.SaveWindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, maximized, wasOpen);

                if (log && changed)
                    manager.Log(string.Format(CultureInfo.InvariantCulture,
                        "[窗口位置] Left={0:F0} Top={1:F0} {2:F0}x{3:F0} | 最大化={4} | 上次开着={5}",
                        bounds.Left, bounds.Top, bounds.Width, bounds.Height, maximized, wasOpen));
            }
            catch (Exception ex)
            {
                if (log)
                    manager.Log("[窗口位置保存失败] " + ex.Message);
            }
        }

        private static void ScheduleCloseCommit()
        {
            CancelPendingCloseCommit();

            DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
            timer.Interval = TimeSpan.FromMilliseconds(CloseCommitDelayMs);
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (ReferenceEquals(closeCommitTimer, timer))
                    closeCommitTimer = null;
                CommitClosedState();
            };
            closeCommitTimer = timer;
            timer.Start();
        }

        private static void CancelPendingCloseCommit()
        {
            if (closeCommitTimer == null)
                return;

            try
            {
                closeCommitTimer.Stop();
            }
            catch
            {
            }
            closeCommitTimer = null;
        }

        // NT8 退出：设置退出标志并取消待提交的「已关闭」，避免正常关机被记成用户关窗。
        public static void NotifyShutdown()
        {
            shutdownInProgress = true;
            CancelPendingCloseCommit();
        }

        // AddOn 重新激活（同一进程内再次启用）时复位。
        public static void ResetShutdownState()
        {
            shutdownInProgress = false;
        }

        // 只有窗口确实关着、且服务仍然存活、且不处于退出流程时才写「上次没开着」。
        private static void CommitClosedState()
        {
            if (shutdownInProgress || currentWindow != null)
                return;

            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            double left, top, width, height;
            bool maximized, wasOpen;
            if (!manager.GetWindowPlacement(out left, out top, out width, out height, out maximized, out wasOpen))
                return;

            manager.SaveWindowPlacement(left, top, width, height, maximized, false);
        }
    }

    public class PositionManagerTab : NTTabPage, NinjaTrader.Gui.Tools.IInstrumentProvider
    {
        private const int MaxLogCharacters = 20000;

        private AccountSelector accountSelector;
        private InstrumentSelector instrumentSelector;
        private NumericStepper stopRiskInput;
        private NumericStepper targetRiskInput;
        private NumericStepper beOffsetInput;
        private QuantityUpDown quantitySelector;
        private NumericStepper tp1PriceInput;
        private TextBlock tp1QtyText;
        private DispatcherTimer tp1QtyTimer;
        private int lastTp1ResetToken;
        private TextBlock monitorStatusText;
        private TextBlock positionText;
        private TextBlock bracketText;
        // v13.10：SL/TP/TP1 用 4 列表格逐格渲染，保证名称 / 数量 / 价格 / 预计盈亏各列对齐。
        private const int MaxBracketLegRows = 3;
        private Grid bracketGrid;
        private TextBlock[,] bracketLegTexts;
        private TextBlock flatAllText;
        private TextBox logBox;
        private Button buyButton;
        private Button sellButton;
        private Button beButton;
        private Button flatAllButton;
        private Button copyLogButton;
        private Button clearLogButton;
        private bool cleanedUp;
        private bool initialSnapshotApplied;
        private bool initialInstrumentLinked;
        private bool updatingInstrumentSelector;
        private bool configuringFromUi;
        private Instrument linkedInstrument;

        // v13.9：盈亏颜色。按用户指定：亏损/负数红色，盈利/正数绿色（与截图中红跌绿涨的美式配色一致）。
        private static readonly Brush PnlLossBrush = CreatePnlBrush(0xF2, 0x5C, 0x5C);
        private static readonly Brush PnlProfitBrush = CreatePnlBrush(0x35, 0xC7, 0x59);

        private static Brush CreatePnlBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static Brush PnlToneBrush(int tone)
        {
            if (tone > 0)
                return PnlProfitBrush;
            if (tone < 0)
                return PnlLossBrush;
            return null;
        }

        // IInstrumentProvider is the NinjaTrader window-linking contract.
        public Instrument Instrument
        {
            get { return linkedInstrument; }
            set { SetLinkedInstrument(value, true); }
        }

        public PositionManagerTab()
        {
            BuildUi();
            ApplyPersistedRiskSettings();
            AttachManager();
            RefreshFromManager();

            accountSelector.SelectionChanged += OnAccountSelectionChanged;
            instrumentSelector.InstrumentChanged += OnInstrumentSelectorChanged;
            stopRiskInput.ValueCommitted += OnRiskInputCommitted;
            targetRiskInput.ValueCommitted += OnRiskInputCommitted;
            beOffsetInput.ValueCommitted += OnRiskInputCommitted;
            Loaded += OnTabLoaded;

            Dispatcher.BeginInvoke(new Action(() => TryAutoConfigure("initial")), DispatcherPriority.Loaded);
        }

        protected override string GetHeaderPart(string variable)
        {
            return "Position Manager";
        }

        protected override void Restore(XElement element)
        {
        }

        protected override void Save(XElement element)
        {
        }

        private void BuildUi()
        {
            ScrollViewer scrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            StackPanel root = new StackPanel
            {
                Margin = new Thickness(12),
                Orientation = Orientation.Vertical
            };

            TextBlock title = new TextBlock
            {
                Text = "POSITION MANAGER",
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(title);

            // Account 与 Instrument 并排（v13.9）：两列各自"标签在上、选择器在下"；
            // 原 Instrument 长说明移入 ToolTip，节省一整行高度。
            Grid selectorGrid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
            selectorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            selectorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            selectorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            StackPanel accountColumn = new StackPanel { Orientation = Orientation.Vertical };
            accountColumn.Children.Add(MakeLabel("Account"));
            accountSelector = new AccountSelector
            {
                Height = 28,
                Margin = new Thickness(0, 2, 0, 0)
            };
            accountSelector.ToolTip = "选择要自动监控和交易的账户。账户选择会自动应用，无需 Start Monitoring。";
            accountColumn.Children.Add(accountSelector);
            Grid.SetColumn(accountColumn, 0);
            selectorGrid.Children.Add(accountColumn);

            StackPanel instrumentColumn = new StackPanel { Orientation = Orientation.Vertical };
            TextBlock instrumentLabel = MakeLabel("Instrument");
            instrumentLabel.ToolTip = "Instrument (use the window link color to sync with other NinjaTrader windows)";
            instrumentColumn.Children.Add(instrumentLabel);
            instrumentSelector = new InstrumentSelector
            {
                Height = 28,
                Margin = new Thickness(0, 2, 0, 0),
                LastUsedGroup = "PositionManagerAddOn"
            };
            instrumentSelector.ToolTip = "使用窗口标题栏的 Instrument Link 颜色，与 Chart、SuperDOM、Order Entry 等窗口联动。";
            instrumentColumn.Children.Add(instrumentSelector);
            Grid.SetColumn(instrumentColumn, 2);
            selectorGrid.Children.Add(instrumentColumn);

            root.Children.Add(selectorGrid);
            linkedInstrument = instrumentSelector.Instrument;

            root.Children.Add(MakeLabel("Initial risk settings (instrument currency; MNQ/NQ usually USD)"));
            Grid riskGrid = new Grid { Margin = new Thickness(0, 4, 0, 8) };
            riskGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            riskGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            riskGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            stopRiskInput = new NumericStepper(10, 0.01, 100000, 1, false);
            targetRiskInput = new NumericStepper(20, 0.01, 100000, 1, false);
            beOffsetInput = new NumericStepper(2, 0, 50, 1, true);
            AddLabeledInput(riskGrid, 0, "Stop Loss $", stopRiskInput);
            AddLabeledInput(riskGrid, 1, "Take Profit $", targetRiskInput);
            AddLabeledInput(riskGrid, 2, "BE Offset ticks", beOffsetInput);
            root.Children.Add(riskGrid);

            TextBlock autoInfo = MakeValueText("Automatic monitoring: starts when both Account and Instrument are selected. No Start button required.", 11, FontWeights.Normal);
            autoInfo.Margin = new Thickness(0, 0, 0, 6);
            autoInfo.Foreground = Brushes.Gray;
            root.Children.Add(autoInfo);

            monitorStatusText = MakeValueText("Auto monitoring: waiting for account + instrument", 13, FontWeights.SemiBold);
            monitorStatusText.Margin = new Thickness(0, 0, 0, 10);
            root.Children.Add(monitorStatusText);

            root.Children.Add(MakeSectionHeader("ACCOUNT POSITION"));
            positionText = MakeValueText("Flat", 16, FontWeights.Bold);
            positionText.Margin = new Thickness(0, 2, 0, 4);
            root.Children.Add(positionText);

            // v13.10：订单信息区 = 提示文本（无活动腿时显示） + 4 列对齐表格（SL / TP / TP1）。
            StackPanel bracketHost = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 12) };

            bracketText = MakeValueText("No managed bracket", 12, FontWeights.Normal);
            bracketHost.Children.Add(bracketText);

            bracketGrid = new Grid { Visibility = Visibility.Collapsed };
            for (int col = 0; col < 4; col++)
                bracketGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bracketLegTexts = new TextBlock[MaxBracketLegRows, 4];
            for (int row = 0; row < MaxBracketLegRows; row++)
            {
                bracketGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int col = 0; col < 4; col++)
                {
                    TextBlock cell = new TextBlock
                    {
                        Text = string.Empty,
                        FontSize = 12,
                        FontWeight = FontWeights.Normal,
                        Visibility = Visibility.Collapsed,
                        Margin = new Thickness(col == 0 ? 0 : 12, 0, 0, 0)
                    };
                    // 价格、预计盈亏两列右对齐，方便纵向比较位数。
                    if (col >= 2)
                        cell.TextAlignment = TextAlignment.Right;
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, col);
                    bracketGrid.Children.Add(cell);
                    bracketLegTexts[row, col] = cell;
                }
            }
            bracketHost.Children.Add(bracketGrid);
            root.Children.Add(bracketHost);

            root.Children.Add(MakeSectionHeader("ORDER TICKET"));
            Grid quantityGrid = new Grid { Margin = new Thickness(0, 4, 0, 8) };
            quantityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            quantityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            TextBlock quantityLabel = MakeLabel("Quantity");
            quantityLabel.VerticalAlignment = VerticalAlignment.Center;
            quantitySelector = new QuantityUpDown
            {
                Value = 1,
                Width = 110,
                Height = 28,
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "使用右侧上下箭头或鼠标滚轮调整数量。"
            };
            Grid.SetColumn(quantitySelector, 1);
            quantityGrid.Children.Add(quantityLabel);
            quantityGrid.Children.Add(quantitySelector);
            root.Children.Add(quantityGrid);

            // ===== TP1（第一止盈）=====
            // 只填价格；数量由开仓数量推算（/2 向上取整），实时显示，无需输入。
            Grid tp1Grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            tp1Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tp1Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });

            TextBlock tp1Label = MakeLabel("TP1 Price");
            tp1Label.VerticalAlignment = VerticalAlignment.Center;
            tp1Label.ToolTip = "第一止盈价格（可选）。留空或填 0 表示本次开仓不下 TP1 单。";
            Grid.SetColumn(tp1Label, 0);
            tp1Grid.Children.Add(tp1Label);

            Grid tp1ValueGrid = new Grid();
            tp1ValueGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            tp1ValueGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            tp1PriceInput = new NumericStepper(0, 0, 1000000, 0.25, false);
            tp1PriceInput.Width = 110;
            tp1PriceInput.HorizontalAlignment = HorizontalAlignment.Left;
            tp1PriceInput.ToolTip = "只填价格。数量自动 = 开仓数量 / 2 向上取整（如 3 -> 2）。";
            Grid.SetColumn(tp1PriceInput, 0);
            tp1ValueGrid.Children.Add(tp1PriceInput);

            tp1QtyText = MakeValueText("Qty: --", 11, FontWeights.Normal);
            tp1QtyText.Foreground = Brushes.Gray;
            tp1QtyText.VerticalAlignment = VerticalAlignment.Center;
            tp1QtyText.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(tp1QtyText, 1);
            tp1ValueGrid.Children.Add(tp1QtyText);

            Grid.SetColumn(tp1ValueGrid, 1);
            tp1Grid.Children.Add(tp1ValueGrid);
            root.Children.Add(tp1Grid);

            // 数量预览需要跟随 Quantity 的即时变化，用轻量计时器刷新（250ms，不干扰输入）。
            tp1QtyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            tp1QtyTimer.Tick += (s, e) => RefreshTp1QuantityPreview();
            tp1QtyTimer.Start();
            RefreshTp1QuantityPreview();

            Grid entryGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            entryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            entryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buyButton = MakeButton("BUY MKT", Brushes.ForestGreen, Brushes.White, 40);
            sellButton = MakeButton("SELL MKT", Brushes.Firebrick, Brushes.White, 40);
            buyButton.Margin = new Thickness(0, 0, 4, 0);
            sellButton.Margin = new Thickness(4, 0, 0, 0);
            buyButton.Click += OnBuyClick;
            sellButton.Click += OnSellClick;
            Grid.SetColumn(sellButton, 1);
            entryGrid.Children.Add(buyButton);
            entryGrid.Children.Add(sellButton);
            root.Children.Add(entryGrid);

            root.Children.Add(MakeSectionHeader("POSITION MANAGEMENT"));
            Grid managementGrid = new Grid { Margin = new Thickness(0, 4, 0, 8) };
            managementGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            managementGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            beButton = MakeButton("Move to BE", Brushes.DarkSlateBlue, Brushes.White, 40);
            flatAllButton = MakeButton("Flat All", Brushes.Firebrick, Brushes.White, 40);
            beButton.Margin = new Thickness(0, 0, 4, 0);
            flatAllButton.Margin = new Thickness(4, 0, 0, 0);
            beButton.Click += OnBEClick;
            flatAllButton.Click += OnFlatAllClick;
            Grid.SetColumn(flatAllButton, 1);
            managementGrid.Children.Add(beButton);
            managementGrid.Children.Add(flatAllButton);
            root.Children.Add(managementGrid);

            flatAllText = MakeValueText("Flat All idle", 11, FontWeights.Normal);
            flatAllText.Margin = new Thickness(0, 0, 0, 10);
            root.Children.Add(flatAllText);

            root.Children.Add(MakeSectionHeader("RECENT LOG"));

            Grid logToolbar = new Grid { Margin = new Thickness(0, 2, 0, 4) };
            logToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            logToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            logToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock logHint = MakeValueText("Drag to select, Ctrl+C to copy, wheel to scroll.", 10, FontWeights.Normal);
            logHint.Foreground = Brushes.Gray;
            logHint.VerticalAlignment = VerticalAlignment.Center;
            logHint.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(logHint, 0);
            logToolbar.Children.Add(logHint);

            copyLogButton = MakeSmallButton("Copy");
            copyLogButton.Margin = new Thickness(0, 0, 4, 0);
            copyLogButton.Click += OnCopyLogClick;
            Grid.SetColumn(copyLogButton, 1);
            logToolbar.Children.Add(copyLogButton);

            clearLogButton = MakeSmallButton("Clear");
            clearLogButton.Click += OnClearLogClick;
            Grid.SetColumn(clearLogButton, 2);
            logToolbar.Children.Add(clearLogButton);

            root.Children.Add(logToolbar);

            // 只读 TextBox：原生支持文本选择、Ctrl+C 复制与滚动，且不会被新日志顶回底部。
            logBox = new TextBox
            {
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                AcceptsReturn = true,
                IsUndoEnabled = false,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Height = 230,
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(4),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                VerticalContentAlignment = VerticalAlignment.Top,
                ToolTip = "可直接选中文本并用 Ctrl+C 复制；滚轮在日志区滚动，不会带动外层页面。"
            };
            logBox.PreviewMouseWheel += OnLogPreviewMouseWheel;
            root.Children.Add(logBox);

            scrollViewer.Content = root;
            Content = scrollViewer;
        }

        private void AttachManager()
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            manager.SnapshotUpdated += OnSnapshotUpdated;
            manager.LogAdded += OnLogAdded;
        }

        private void OnTabLoaded(object sender, RoutedEventArgs e)
        {
            TryAutoConfigure("loaded");
        }

        private void OnAccountSelectionChanged(object sender, EventArgs e)
        {
            TryAutoConfigure("account changed");
        }

        private void OnInstrumentSelectorChanged(object sender, EventArgs e)
        {
            if (updatingInstrumentSelector || instrumentSelector == null || instrumentSelector.Instrument == null)
                return;

            SetLinkedInstrument(instrumentSelector.Instrument, true);
        }

        private void SetLinkedInstrument(Instrument value, bool propagate)
        {
            if (value == null || cleanedUp)
                return;

            bool changed = linkedInstrument == null || linkedInstrument.FullName != value.FullName;
            linkedInstrument = value;

            if (instrumentSelector != null && (instrumentSelector.Instrument == null ||
                instrumentSelector.Instrument.FullName != value.FullName))
            {
                updatingInstrumentSelector = true;
                instrumentSelector.Instrument = value;
                updatingInstrumentSelector = false;
            }

            if (changed)
            {
                TryAutoConfigure("instrument/link changed");

                if (propagate && linkedInstrument != null &&
                    string.Equals(linkedInstrument.FullName, value.FullName, StringComparison.Ordinal))
                    PropagateInstrumentChange(value);
            }
        }

        private void RefreshFromManager()
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            PositionManagerSnapshot snapshot = manager.GetSnapshot();
            ApplySnapshot(snapshot);
            if (snapshot.IsConfigured && !initialSnapshotApplied)
            {
                stopRiskInput.Text = snapshot.StopLossRiskAmount.ToString("0.##", CultureInfo.InvariantCulture);
                targetRiskInput.Text = snapshot.TakeProfitTargetAmount.ToString("0.##", CultureInfo.InvariantCulture);
                beOffsetInput.Text = snapshot.BreakevenOffsetTicks.ToString(CultureInfo.InvariantCulture);
                initialSnapshotApplied = true;
            }

            // 输入框的值来自持久化设置，但合约联动仍需在重开面板时恢复一次。
            if (snapshot.IsConfigured && !initialInstrumentLinked)
            {
                Instrument activeInstrument = NinjaTrader.Cbi.Instrument.GetInstrument(snapshot.ActiveInstrumentName);
                if (activeInstrument != null)
                {
                    if (linkedInstrument == null)
                        SetLinkedInstrument(activeInstrument, false);
                    initialInstrumentLinked = true;
                }
            }

            foreach (string line in manager.GetRecentLogs())
                AppendLogText(line);

            if (logBox != null && !cleanedUp)
                logBox.ScrollToEnd();
        }

        private void OnRiskInputCommitted(object sender, EventArgs e)
        {
            // 先落盘，再应用：即使因持仓锁定而无法切换监控目标，用户刚输入的风险参数也不会丢。
            TrySaveRiskSettings();
            TryAutoConfigure("risk settings changed");
        }

        // 打开面板时显示上次保存的值（无需账户/合约已配置）。
        private void ApplyPersistedRiskSettings()
        {
            try
            {
                PositionManagerService manager = PositionManagerAddOn.Manager;
                if (manager == null)
                    return;

                double stopAmount;
                double targetAmount;
                int beOffsetTicks;
                manager.GetRiskSettings(out stopAmount, out targetAmount, out beOffsetTicks);

                if (stopAmount > 0)
                    stopRiskInput.Text = stopAmount.ToString("0.##", CultureInfo.InvariantCulture);
                if (targetAmount > 0)
                    targetRiskInput.Text = targetAmount.ToString("0.##", CultureInfo.InvariantCulture);
                if (beOffsetTicks >= 0 && beOffsetTicks <= 50)
                    beOffsetInput.Text = beOffsetTicks.ToString(CultureInfo.InvariantCulture);

                // 初值已从持久化设置填入；避免后续快照在用户编辑时又覆盖输入框。
                initialSnapshotApplied = true;
            }
            catch (Exception ex)
            {
                LogLocal("[设置载入失败] " + ex.Message);
            }
        }

        private void TrySaveRiskSettings()
        {
            try
            {
                PositionManagerService manager = PositionManagerAddOn.Manager;
                if (manager == null)
                    return;

                double stopAmount;
                double targetAmount;
                double beOffsetTicks;
                if (!stopRiskInput.TryGetValue(out stopAmount) || stopAmount <= 0)
                    return;
                if (!targetRiskInput.TryGetValue(out targetAmount) || targetAmount <= 0)
                    return;
                if (!beOffsetInput.TryGetValue(out beOffsetTicks) || beOffsetTicks < 0 || beOffsetTicks > 50)
                    return;

                manager.SaveRiskSettings(stopAmount, targetAmount, (int)Math.Round(beOffsetTicks));
            }
            catch (Exception ex)
            {
                LogLocal("[设置保存失败] " + ex.Message);
            }
        }

        private void TryAutoConfigure(string reason)
        {
            if (cleanedUp || configuringFromUi || accountSelector == null || instrumentSelector == null)
                return;

            Account selectedAccount = accountSelector.SelectedAccount;
            Instrument selectedInstrument = linkedInstrument ?? instrumentSelector.Instrument;
            if (selectedAccount == null || selectedInstrument == null)
            {
                if (monitorStatusText != null)
                    monitorStatusText.Text = "Auto monitoring: waiting for account + instrument selection";
                return;
            }

            double stopRisk;
            double targetRisk;
            double beOffsetValue;
            if (!stopRiskInput.TryGetValue(out stopRisk) || stopRisk <= 0 ||
                !targetRiskInput.TryGetValue(out targetRisk) || targetRisk <= 0 ||
                !beOffsetInput.TryGetValue(out beOffsetValue) || beOffsetValue < 0 || beOffsetValue > 50 ||
                Math.Abs(beOffsetValue - Math.Round(beOffsetValue)) > 0.000001)
            {
                if (monitorStatusText != null)
                    monitorStatusText.Text = "Auto monitoring paused: enter valid risk values.";
                return;
            }

            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
            {
                monitorStatusText.Text = "Auto monitoring unavailable: AddOn service is not running.";
                return;
            }

            PositionManagerSnapshot before = manager.GetSnapshot();
            bool sameTarget = before.IsConfigured &&
                string.Equals(before.ActiveAccountName, selectedAccount.Name, StringComparison.Ordinal) &&
                string.Equals(before.ActiveInstrumentName, selectedInstrument.FullName, StringComparison.Ordinal);

            if (before.IsConfigured && !before.CanChangeSelection && !sameTarget)
            {
                monitorStatusText.Text = string.Format("Monitoring locked to {0} | {1}. Flatten and clear this AddOn's brackets before switching.",
                    before.ActiveAccountName, before.ActiveInstrumentName);
                if (!string.Equals(before.ActiveInstrumentName, selectedInstrument.FullName, StringComparison.Ordinal))
                {
                    Instrument restore = NinjaTrader.Cbi.Instrument.GetInstrument(before.ActiveInstrumentName);
                    if (restore != null)
                        SetLinkedInstrument(restore, true);
                }
                LogLocal("[自动监控] 当前仓位/保护单尚未结束，阻止切换账户或合约。");
                return;
            }

            string message;
            bool ok;
            configuringFromUi = true;
            try
            {
                ok = manager.Configure(selectedAccount, selectedInstrument, stopRisk, targetRisk,
                    (int)Math.Round(beOffsetValue), out message);
            }
            finally
            {
                configuringFromUi = false;
            }

            if (!ok)
            {
                monitorStatusText.Text = "Auto monitoring not changed: " + message;
                LogLocal("[自动监控未应用] " + message);
                return;
            }

            monitorStatusText.Text = "Auto monitoring: " + selectedAccount.Name + " | " + selectedInstrument.FullName;
            if (!sameTarget)
                LogLocal("[自动监控已启动] " + selectedAccount.Name + " | " + selectedInstrument.FullName + "。无需点击 Start。原因=" + reason);
        }

        private void OnBuyClick(object sender, RoutedEventArgs e)
        {
            SubmitTicketOrder(true);
        }

        private void OnSellClick(object sender, RoutedEventArgs e)
        {
            SubmitTicketOrder(false);
        }

        private void SubmitTicketOrder(bool buy)
        {
            int quantity = quantitySelector == null ? 0 : quantitySelector.Value;
            if (quantity <= 0 || quantity > 1000)
            {
                LogLocal("[UI] Quantity 必须是 1 到 1000 之间的整数。");
                return;
            }

            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            // TP1 价格：0 或留空表示本次开仓不下 TP1 单。
            double tp1Price = 0;
            if (tp1PriceInput != null && !tp1PriceInput.TryGetValue(out tp1Price))
            {
                tp1Price = 0;
                if (!string.IsNullOrWhiteSpace(tp1PriceInput.Text))
                    LogLocal("[UI] TP1 Price 不是有效价格，本次按「不下 TP1 单」处理。");
            }

            string message;
            if (!manager.SubmitMarketEntry(buy, quantity, tp1Price, out message))
                LogLocal("[下单未提交] " + message);
            else
                LogLocal("[市价单] " + message);
        }

        // TP1 数量预览：= 开仓数量 / 2 向上取整（3 -> 2，4 -> 2，1 -> 1）。
        private void RefreshTp1QuantityPreview()
        {
            if (tp1QtyText == null)
                return;

            try
            {
                int quantity = quantitySelector == null ? 0 : quantitySelector.Value;
                int tp1Quantity = quantity <= 0 ? 0 : (quantity + 1) / 2;
                string text = tp1Quantity <= 0
                    ? "Qty: --"
                    : string.Format("Qty: {0}  ({1} / 2，向上取整)", tp1Quantity, quantity);
                if (tp1QtyText.Text != text)
                    tp1QtyText.Text = text;
            }
            catch
            {
            }
        }

        private void OnBEClick(object sender, RoutedEventArgs e)
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            string message;
            if (!manager.MoveStopToBreakeven(out message))
                LogLocal("[Move to BE] " + message);
        }

        private void OnFlatAllClick(object sender, RoutedEventArgs e)
        {
            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager == null)
                return;

            string message;
            if (!manager.ExecuteFlatAll(out message))
                LogLocal("[Flat All] " + message);
        }

        private void OnSnapshotUpdated(PositionManagerSnapshot snapshot)
        {
            if (cleanedUp || Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    ApplySnapshot(snapshot);
                }
                catch (Exception ex)
                {
                    AppendLogText(DateTime.Now.ToString("HH:mm:ss") + " [UI] 刷新面板失败：" + ex.Message);
                }
            }));
        }

        private void ApplySnapshot(PositionManagerSnapshot snapshot)
        {
            if (snapshot == null || cleanedUp)
                return;

            // 下单成功后服务端会推进该计数，UI 据此清空 TP1 价格输入框（只清一次）。
            if (tp1PriceInput != null && snapshot.Tp1InputResetToken != lastTp1ResetToken)
            {
                lastTp1ResetToken = snapshot.Tp1InputResetToken;
                tp1PriceInput.Text = "0";
            }

            monitorStatusText.Text = snapshot.MonitorStatus;
            RenderPositionText(snapshot);
            RenderBracketText(snapshot);
            flatAllText.Text = snapshot.FlatAllText;
            flatAllButton.IsEnabled = !snapshot.FlatAllBusy;
            flatAllButton.Content = snapshot.FlatAllBusy ? "Flattening..." : "Flat All";
            buyButton.IsEnabled = snapshot.IsConfigured && !snapshot.FlatAllBusy;
            sellButton.IsEnabled = snapshot.IsConfigured && !snapshot.FlatAllBusy;
            beButton.IsEnabled = snapshot.IsConfigured && !snapshot.FlatAllBusy;
            accountSelector.IsEnabled = snapshot.CanChangeSelection;
            instrumentSelector.IsEnabled = snapshot.CanChangeSelection;

            if (snapshot.IsConfigured && !initialSnapshotApplied)
            {
                stopRiskInput.Text = snapshot.StopLossRiskAmount.ToString("0.##", CultureInfo.InvariantCulture);
                targetRiskInput.Text = snapshot.TakeProfitTargetAmount.ToString("0.##", CultureInfo.InvariantCulture);
                beOffsetInput.Text = snapshot.BreakevenOffsetTicks.ToString(CultureInfo.InvariantCulture);
                initialSnapshotApplied = true;
            }
        }

        // v13.9：仓位行 = "方向 手数  |  PnL: 金额"。金额按符号上色（亏损红 / 盈利绿 / 中性默认色）。
        private void RenderPositionText(PositionManagerSnapshot snapshot)
        {
            positionText.Inlines.Clear();

            string head = !string.IsNullOrEmpty(snapshot.PositionHeadText)
                ? snapshot.PositionHeadText
                : snapshot.PositionText;
            if (string.IsNullOrEmpty(head))
                return;

            positionText.Inlines.Add(new System.Windows.Documents.Run(head));

            if (string.IsNullOrEmpty(snapshot.PositionPnlText))
                return;

            positionText.Inlines.Add(new System.Windows.Documents.Run("  |  PnL: "));
            System.Windows.Documents.Run pnlRun = new System.Windows.Documents.Run(snapshot.PositionPnlText);
            Brush brush = PnlToneBrush(snapshot.PositionPnlTone);
            if (brush != null)
                pnlRun.Foreground = brush;
            positionText.Inlines.Add(pnlRun);
        }

        // v13.10：订单信息改为 4 列表格（名称 / 数量 / 价格 / 预计盈亏），各列按最宽内容自动对齐；
        // 预计盈亏单独上色。没有活动腿时回退到单行提示文本。
        private void RenderBracketText(PositionManagerSnapshot snapshot)
        {
            List<BracketLegSnapshot> legs = snapshot.BracketLegs;
            bool hasLegs = legs != null && legs.Count > 0;

            bracketText.Visibility = hasLegs ? Visibility.Collapsed : Visibility.Visible;
            bracketGrid.Visibility = hasLegs ? Visibility.Visible : Visibility.Collapsed;

            if (!hasLegs)
            {
                bracketText.Text = snapshot.BracketText ?? string.Empty;
                return;
            }

            for (int row = 0; row < MaxBracketLegRows; row++)
            {
                BracketLegSnapshot leg = row < legs.Count ? legs[row] : null;
                if (leg == null)
                {
                    for (int col = 0; col < 4; col++)
                    {
                        bracketLegTexts[row, col].Text = string.Empty;
                        bracketLegTexts[row, col].Visibility = Visibility.Collapsed;
                    }
                    continue;
                }

                SetBracketCell(row, 0, leg.Name, null);
                SetBracketCell(row, 1, leg.QtyText, null);
                SetBracketCell(row, 2, leg.PriceText, null);
                SetBracketCell(row, 3, leg.PnlText, PnlToneBrush(leg.PnlTone));
            }
        }

        private void SetBracketCell(int row, int col, string text, Brush foreground)
        {
            TextBlock cell = bracketLegTexts[row, col];
            cell.Text = text ?? string.Empty;
            if (foreground != null)
                cell.Foreground = foreground;
            else
                cell.ClearValue(TextBlock.ForegroundProperty);
            cell.Visibility = string.IsNullOrEmpty(cell.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnLogAdded(string line)
        {
            if (cleanedUp || Dispatcher.HasShutdownStarted)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    AddLogLine(line);
                }
                catch
                {
                }
            }));
        }

        private void LogLocal(string message)
        {
            AddLogLine(DateTime.Now.ToString("HH:mm:ss") + " " + message);
        }

        private void AddLogLine(string line)
        {
            if (logBox == null || cleanedUp)
                return;

            AppendLogText(line ?? string.Empty);
        }

        // 只有当用户正停留在日志底部时才自动跟随；向上翻阅时不再被新日志拽回底部。
        private void AppendLogText(string line)
        {
            if (logBox == null || cleanedUp)
                return;

            bool atBottom = IsLogAtBottom();
            if (logBox.Text.Length > 0)
                logBox.AppendText(Environment.NewLine);
            logBox.AppendText(line);

            if (atBottom)
            {
                TrimLogIfNeeded();
                logBox.ScrollToEnd();
            }
        }

        private bool IsLogAtBottom()
        {
            if (logBox == null)
                return true;

            return logBox.VerticalOffset >= logBox.ExtentHeight - logBox.ViewportHeight - 2.0;
        }

        private void TrimLogIfNeeded()
        {
            if (logBox == null || logBox.Text.Length <= MaxLogCharacters)
                return;

            string text = logBox.Text;
            int cut = text.Length - MaxLogCharacters;
            int newline = text.IndexOf('\n', Math.Max(0, Math.Min(cut, text.Length - 1)));
            logBox.Text = newline >= 0 && newline + 1 < text.Length ? text.Substring(newline + 1) : text.Substring(cut);
            logBox.CaretIndex = logBox.Text.Length;
        }

        private void OnLogPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (logBox == null)
                return;

            logBox.ScrollToVerticalOffset(logBox.VerticalOffset - (e.Delta / 120.0) * 48.0);
            e.Handled = true;
        }

        private void OnCopyLogClick(object sender, RoutedEventArgs e)
        {
            if (logBox == null)
                return;

            try
            {
                string text = string.IsNullOrEmpty(logBox.SelectedText) ? logBox.Text : logBox.SelectedText;
                if (!string.IsNullOrEmpty(text))
                    Clipboard.SetText(text);
            }
            catch (Exception ex)
            {
                AppendLogText(DateTime.Now.ToString("HH:mm:ss") + " [UI] 复制失败：" + ex.Message);
            }
        }

        private void OnClearLogClick(object sender, RoutedEventArgs e)
        {
            if (logBox != null)
                logBox.Clear();
        }

        public override void Cleanup()
        {
            cleanedUp = true;
            Loaded -= OnTabLoaded;

            if (tp1QtyTimer != null)
            {
                try
                {
                    tp1QtyTimer.Stop();
                }
                catch
                {
                }
                tp1QtyTimer = null;
            }

            PositionManagerService manager = PositionManagerAddOn.Manager;
            if (manager != null)
            {
                manager.SnapshotUpdated -= OnSnapshotUpdated;
                manager.LogAdded -= OnLogAdded;
            }

            if (accountSelector != null)
                accountSelector.SelectionChanged -= OnAccountSelectionChanged;
            if (instrumentSelector != null)
                instrumentSelector.InstrumentChanged -= OnInstrumentSelectorChanged;
            if (stopRiskInput != null)
                stopRiskInput.ValueCommitted -= OnRiskInputCommitted;
            if (targetRiskInput != null)
                targetRiskInput.ValueCommitted -= OnRiskInputCommitted;
            if (beOffsetInput != null)
                beOffsetInput.ValueCommitted -= OnRiskInputCommitted;

            if (buyButton != null)
                buyButton.Click -= OnBuyClick;
            if (sellButton != null)
                sellButton.Click -= OnSellClick;
            if (beButton != null)
                beButton.Click -= OnBEClick;
            if (flatAllButton != null)
                flatAllButton.Click -= OnFlatAllClick;
            if (copyLogButton != null)
                copyLogButton.Click -= OnCopyLogClick;
            if (clearLogButton != null)
                clearLogButton.Click -= OnClearLogClick;
            if (logBox != null)
                logBox.PreviewMouseWheel -= OnLogPreviewMouseWheel;

            base.Cleanup();
        }

        private static TextBlock MakeLabel(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 2, 0, 1)
            };
        }

        private static TextBlock MakeValueText(string text, double fontSize, FontWeight weight)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = weight,
                TextWrapping = TextWrapping.Wrap
            };
        }

        private static TextBlock MakeSectionHeader(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 6, 0, 2)
            };
        }

        private static Button MakeButton(string text, Brush background, Brush foreground, double height)
        {
            return new Button
            {
                Content = text,
                Height = height,
                Background = background,
                Foreground = foreground,
                FontWeight = FontWeights.Bold,
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0)
            };
        }

        private static Button MakeSmallButton(string text)
        {
            return new Button
            {
                Content = text,
                Height = 20,
                MinWidth = 46,
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand
            };
        }

        private static void AddLabeledInput(Grid grid, int column, string label, NumericStepper input)
        {
            StackPanel panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 6, 0) };
            panel.Children.Add(MakeLabel(label));
            panel.Children.Add(input);
            Grid.SetColumn(panel, column);
            grid.Children.Add(panel);
        }
    }

    // Small WPF numeric spinner for risk-budget and BE-offset inputs.
    public class NumericStepper : Grid
    {
        private readonly TextBox editor;
        private readonly Button upButton;
        private readonly Button downButton;
        private readonly double minimum;
        private readonly double maximum;
        private readonly double step;
        private readonly bool integerOnly;
        private double lastValidValue;

        public event EventHandler ValueCommitted;

        public string Text
        {
            get { return editor.Text; }
            set { editor.Text = value ?? string.Empty; }
        }

        public NumericStepper(double initialValue, double min, double max, double stepValue, bool useInteger)
        {
            minimum = min;
            maximum = max;
            step = stepValue;
            integerOnly = useInteger;
            lastValidValue = Clamp(initialValue);

            Height = 28;
            MinWidth = 55;
            ToolTip = "Use the up/down buttons or mouse wheel to adjust. You can also type a value.";

            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });

            editor = new TextBox
            {
                Text = Format(lastValidValue),
                Height = 28,
                MinWidth = 35,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 1, 2, 1)
            };
            Grid.SetColumn(editor, 0);
            Children.Add(editor);

            StackPanel buttons = new StackPanel { Orientation = Orientation.Vertical };
            upButton = MakeSpinButton("▲");
            downButton = MakeSpinButton("▼");
            upButton.Click += (s, e) => Nudge(1);
            downButton.Click += (s, e) => Nudge(-1);
            buttons.Children.Add(upButton);
            buttons.Children.Add(downButton);
            Grid.SetColumn(buttons, 1);
            Children.Add(buttons);

            PreviewMouseWheel += OnPreviewMouseWheel;
            editor.PreviewKeyDown += OnEditorKeyDown;
            editor.LostKeyboardFocus += OnEditorLostKeyboardFocus;
        }

        public bool TryGetValue(out double value)
        {
            return TryParse(editor.Text, out value) && value >= minimum && value <= maximum &&
                (!integerOnly || Math.Abs(value - Math.Round(value)) < 0.000001);
        }

        private static Button MakeSpinButton(string glyph)
        {
            return new Button
            {
                Content = glyph,
                Height = 14,
                MinHeight = 14,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                FontSize = 8,
                FontWeight = FontWeights.Bold,
                Focusable = false,
                IsTabStop = false,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                BorderThickness = new Thickness(0.5)
            };
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            Nudge(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        }

        private void OnEditorKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitEditor(true);
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                Nudge(1);
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
            {
                Nudge(-1);
                e.Handled = true;
            }
        }

        private void OnEditorLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            CommitEditor(true);
        }

        private void Nudge(int direction)
        {
            double current;
            if (!TryParse(editor.Text, out current))
                current = lastValidValue;

            double next = Clamp(current + direction * step);
            if (integerOnly)
                next = Math.Round(next, MidpointRounding.AwayFromZero);

            lastValidValue = next;
            editor.Text = Format(next);
            editor.CaretIndex = editor.Text.Length;
            RaiseValueCommitted();
        }

        private void CommitEditor(bool notify)
        {
            double value;
            if (!TryParse(editor.Text, out value))
            {
                editor.Text = Format(lastValidValue);
                return;
            }

            value = Clamp(value);
            if (integerOnly)
                value = Math.Round(value, MidpointRounding.AwayFromZero);

            bool changed = Math.Abs(value - lastValidValue) > 0.0000001;
            lastValidValue = value;
            editor.Text = Format(value);
            if (notify && changed)
                RaiseValueCommitted();
        }

        private double Clamp(double value)
        {
            return Math.Max(minimum, Math.Min(maximum, value));
        }

        private string Format(double value)
        {
            return integerOnly ? ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture) :
                value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static bool TryParse(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                   double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void RaiseValueCommitted()
        {
            EventHandler handler = ValueCommitted;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }
    }

    // 面板单条保护腿的展示信息（v13.9 / v13.10）：分列文本 + 预计盈亏 + 颜色倾向（-1 亏损红 / +1 盈利绿 / 0 默认色）。
    public class BracketLegSnapshot
    {
        public string Text { get; set; }       // 纯文本版："SL Working | Qty 2 | 27552"
        public string Name { get; set; }       // v13.10 对齐用："SL Working"
        public string QtyText { get; set; }    // "Qty 2"
        public string PriceText { get; set; }  // "27552"
        public string PnlText { get; set; }
        public int PnlTone { get; set; }
    }

    public class PositionManagerSnapshot
    {
        public bool IsConfigured { get; set; }
        public bool FlatAllBusy { get; set; }
        public bool CanChangeSelection { get; set; }
        public string MonitorStatus { get; set; }
        public string PositionText { get; set; }
        public string BracketText { get; set; }
        // v13.9：结构化展示字段（UI 用 Inlines 给盈亏上色）；PositionText/BracketText 保留为纯文本版本。
        public string PositionHeadText { get; set; }   // "Long  2 contracts" / "No account / instrument selected"
        public string PositionPnlText { get; set; }    // "-$100" / "$100" / "$0" / "--"；未配置时为空
        public int PositionPnlTone { get; set; }       // -1 红 / +1 绿 / 0 默认色
        public List<BracketLegSnapshot> BracketLegs { get; set; }
        public string FlatAllText { get; set; }
        public double StopLossRiskAmount { get; set; }
        public double TakeProfitTargetAmount { get; set; }
        public int BreakevenOffsetTicks { get; set; }
        public string ActiveAccountName { get; set; }
        public string ActiveInstrumentName { get; set; }
        // 每次市价单成功提交后递增，UI 据此清空 TP1 价格输入框。
        public int Tp1InputResetToken { get; set; }
    }

    public class PositionManagerService : IDisposable
    {
        // 单笔订单某个目标数量的尝试记录：最多 3 次，间隔至少 1.5 秒。
        private sealed class QuantitySyncState
        {
            public int TargetQuantity;
            public int Attempts;
            public DateTime LastAttemptUtc;
        }

        private const int MaxQuantitySyncAttemptsPerTarget = 3;
        private const int QuantitySyncRetryDelayMs = 1500;
        private const int BracketRepairDelayMs = 2000;
        private const int MaxOrderOperationsPerMinute = 20;
        private const int PriceGuardWindowSeconds = 4;
        private const int MaxPriceGuardCorrections = 1;

        // TP1 成交后等持仓数量落地（Account.Positions 滞后实测 25~500ms）再推保本，
        // 避免在"仓位已平、快照仍是旧数量"的窗口里把止损设到错误的一侧。
        private const int AutoBreakevenDelayMs = 600;

        // 自动补腿总开关（v13.7 起关闭）：保护腿只在建仓时创建一次；之后缺失不自动重建。
        // 原因：平仓腿成交瞬间 NT8 会联动撤另一腿，此时补腿会用同一 OCO ID 再提交，
        // 与 NT8 的 OCO 处理并发冲突（曾导致订单引擎卡死、进程 AppHang）。
        private const bool AutoRepairMissingLegsEnabled = false;
        // 退出腿刚成交后的静默窗口：期间不把"腿已进入终态"误报成"腿缺失"。
        private const int ExitFillQuietMs = 2000;

        // v13.12：退出腿刚成交后的防误调窗口。此窗口内只禁止「调大主 TP 手数」——
        // 成交事件可能早于 Account.Positions 更新（实测同毫秒），否则会把已分给 TP1 的手数
        // 又加回主 TP（TP1 Filled 时快照仍为 6、TP1 剩余 0 → 公式算出 6）。
        private const int ExitFillQuantitySyncQuietMs = 1000;

        // v13.9：行情驱动的 PnL 刷新节流（≤ 5 次/秒，仅当有持仓且面板已订阅时才刷新）。
        private const int PnlRefreshIntervalMs = 200;
        private DateTime lastPnlRefreshUtc = DateTime.MinValue;

        private readonly Dispatcher dispatcher;
        private readonly DispatcherTimer watchdog;
        private readonly Queue<string> recentLogs = new Queue<string>();
        private readonly HashSet<string> ownedOcoIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, QuantitySyncState> quantitySyncStates = new Dictionary<string, QuantitySyncState>(StringComparer.Ordinal);
        private readonly List<DateTime> orderOpTimestamps = new List<DateTime>();

        private Account account;
        private Instrument instrument;
        private bool configured;
        private bool disposed;
        private bool marketDataSubscribed;
        private double stopLossRiskAmount = 10.0;
        private double takeProfitTargetAmount = 20.0;
        private int breakevenOffsetTicks = 2;

        // 面板窗口位置：与风险参数同文件、由本服务单点写入（AddOn 窗口不进 NT8 workspace 存档）。
        private double windowLeft = double.NaN;
        private double windowTop = double.NaN;
        private double windowWidth = 470;
        private double windowHeight = 800;
        private bool windowMaximized;
        private bool windowWasOpen;

        // 风险参数的持久化：写在 NinjaTrader 用户目录下，下次启动自动载入。
        private string settingsFilePath;
        private string lastSavedSettingsSignature = string.Empty;
        private double lastBid;
        private double lastAsk;

        private string instanceToken;
        private string stopOrderName;
        private string targetOrderName;
        private string tp1OrderName;
        private string activeOcoId;
        private int ticketSequence;

        // ===== 价格记录的单一来源 =====
        // 只在两个时机写入：1) 初始 bracket 建立（每个持仓周期仅一次）；
        // 2) 从实盘订单对象读到的、已被经纪商确认的工作价（手动改价也走这里）。
        // 数量同步与补腿一律使用它们，绝不按开仓均价重算。
        private double managedStopPrice;
        private double managedTargetPrice;

        // 本次建仓的「下单数量」：市价单视为全部成交，bracket 与 TP1 都按它计算。
        // 分批成交时若按 Account.Positions 的已成交量算，止损距离会被稀释、TP1 会少一手。
        private int pendingEntryQuantity;
        // 建仓单本身：成交过程中持仓量还在变，此时不要按"已成交量"去收敛保护腿。
        private Order pendingEntryOrder;
        private DateTime pendingEntryOrderUtc = DateTime.MinValue;

        // ===== TP1（第一止盈）=====
        // 只填价格，数量 = ceil(开仓数量 / 2)。一次建仓只用一次，用后清零。
        private double pendingTp1Price;
        // 市价单成功提交后 +1；UI 比对到变化就清空 TP1 价格输入框。
        private int tp1InputResetToken;

        // ===== TP1 成交后自动保本 =====
        private DateTime autoBePendingUtc = DateTime.MinValue;
        private bool autoBeDoneForCycle;

        // ===== 价格守护 =====
        private double expectedStopPrice;
        private double expectedTargetPrice;
        private DateTime priceGuardUntilUtc = DateTime.MinValue;
        private int priceGuardCorrections;

        private Order activeStopOrder;
        private Order activeTargetOrder;
        private Order activeTp1Order;
        private DateTime flatObservedSince = DateTime.MinValue;
        private DateTime lastBracketRepairAttempt = DateTime.MinValue;
        private DateTime pendingBracketWaitStartedUtc = DateTime.MinValue;
        private bool pendingBracketWaitLogged;

        // 一个持仓周期只允许创建一次初始保护单。这是"不会被按均价重算"的结构性闸门。
        private bool bracketIssuedForCurrentPosition;

        private MarketPosition lastObservedSide = MarketPosition.Flat;
        private MarketPosition latestSide = MarketPosition.Flat;
        private int latestQuantity;
        private double latestAveragePrice;
        private bool isManagingPosition;
        private MarketPosition managedSide = MarketPosition.Flat;
        private bool pendingBracketCreation;
        private MarketPosition pendingBracketSide = MarketPosition.Flat;
        private int pendingBracketQuantity;
        private double pendingBracketAveragePrice;
        private bool suppressBracketUntilFlat;

        private bool stopLegRepairBlocked;
        private bool targetLegRepairBlocked;
        private DateTime lastExitFillUtc = DateTime.MinValue;
        private DateTime lastBracketSubmitUtc = DateTime.MinValue;
        private bool missingStopLoggedForCycle;
        private bool missingTargetLoggedForCycle;
        private bool otherStopHandledLogged;
        private bool otherTargetHandledLogged;
        private string lastLoggedPositionSignature = string.Empty;
        private string lastQuantityMismatchKey = string.Empty;

        private bool flatAllBusy;
        private bool flatAllFilledHandled;
        private string flatAllCloseOrderName;
        private Order flatAllCloseOrder;
        private int flatAllSequence;
        private DateTime flatAllSubmitTime = DateTime.MinValue;
        private bool flatAllInitializedCancelRequested;
        private bool flatAllInitializedTimeoutLogged;
        private string flatAllStatus = "Flat All idle";
        private string monitorStatus = "Monitoring: not configured";
        private string lastStatusMessage = "Not configured";

        public event Action<PositionManagerSnapshot> SnapshotUpdated;
        public event Action<string> LogAdded;

        public PositionManagerService()
        {
            dispatcher = Application.Current != null ? Application.Current.Dispatcher : Core.Globals.RandomDispatcher;
            watchdog = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            watchdog.Tick += OnWatchdogTick;
            instanceToken = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            stopOrderName = "PM" + instanceToken + "SL";
            targetOrderName = "PM" + instanceToken + "TP";
            tp1OrderName = "PM" + instanceToken + "TP1";

            // 启动时载入上次保存的风险参数（Stop Loss $ / Take Profit $ / BE offset）。
            LoadSettings();
        }

        public bool Configure(Account selectedAccount, Instrument selectedInstrument,
            double stopRiskAmount, double targetRiskAmount, int beOffsetTicks, out string message)
        {
            message = string.Empty;
            if (disposed)
            {
                message = "后台服务已经停止。";
                return false;
            }
            if (selectedAccount == null || selectedInstrument == null)
            {
                message = "必须同时选择账户和合约。";
                return false;
            }
            if (stopRiskAmount <= 0 || targetRiskAmount <= 0 || beOffsetTicks < 0 || beOffsetTicks > 50)
            {
                message = "风险金额必须大于 0，BE 偏移必须在 0 到 50 ticks。";
                return false;
            }

            bool sameSelection = configured && account == selectedAccount && instrument == selectedInstrument;
            if (configured && !sameSelection)
            {
                MarketPosition oldSide;
                int oldQuantity;
                double oldAverage;
                ReadPosition(account, instrument, out oldSide, out oldQuantity, out oldAverage);

                if (flatAllBusy || isManagingPosition || oldSide != MarketPosition.Flat || HasActiveOurExitLegs())
                {
                    message = "当前账户/合约仍有持仓、自动保护单或 Flat All 操作。请先在原账户合约平仓并处理完本实例保护单，再切换账户或合约。";
                    return false;
                }

                UnsubscribeAccountAndMarketData();
                ownedOcoIds.Clear();
                quantitySyncStates.Clear();
                activeOcoId = null;
                isManagingPosition = false;
                managedSide = MarketPosition.Flat;
                pendingBracketCreation = false;
            }

            stopLossRiskAmount = stopRiskAmount;
            takeProfitTargetAmount = targetRiskAmount;
            breakevenOffsetTicks = beOffsetTicks;

            if (!sameSelection)
            {
                account = selectedAccount;
                instrument = selectedInstrument;
                instanceToken = Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                stopOrderName = "PM" + instanceToken + "SL";
                targetOrderName = "PM" + instanceToken + "TP";
                tp1OrderName = "PM" + instanceToken + "TP1";
                ticketSequence = 0;
                latestSide = MarketPosition.Flat;
                latestQuantity = 0;
                latestAveragePrice = 0;
                isManagingPosition = false;
                managedSide = MarketPosition.Flat;
                activeOcoId = null;
                activeStopOrder = null;
                activeTargetOrder = null;
                managedStopPrice = 0;
                managedTargetPrice = 0;
                expectedStopPrice = 0;
                expectedTargetPrice = 0;
                priceGuardUntilUtc = DateTime.MinValue;
                priceGuardCorrections = 0;
                flatObservedSince = DateTime.MinValue;
                lastBracketRepairAttempt = DateTime.MinValue;
                pendingBracketCreation = false;
                suppressBracketUntilFlat = false;
                bracketIssuedForCurrentPosition = false;
                ownedOcoIds.Clear();
                quantitySyncStates.Clear();
                stopLegRepairBlocked = false;
                targetLegRepairBlocked = false;
                otherStopHandledLogged = false;
                otherTargetHandledLogged = false;
                lastLoggedPositionSignature = string.Empty;
                lastQuantityMismatchKey = string.Empty;

                ReadPosition(account, instrument, out latestSide, out latestQuantity, out latestAveragePrice);
                lastObservedSide = latestSide;

                account.PositionUpdate += OnAccountPositionUpdate;
                account.OrderUpdate += OnAccountOrderUpdate;
                account.ExecutionUpdate += OnAccountExecutionUpdate;
                SubscribeMarketData();
                configured = true;

                monitorStatus = string.Format("Monitoring: {0} | {1}", account.Name, instrument.FullName);
                if (latestSide == MarketPosition.Flat)
                    Log("[监控已启动] 当前空仓；从下一次新开仓开始自动创建保护单。");
                else
                    Log(string.Format("[启动基线] 账户已有 {0} {1} 手。本 AddOn 不接管启动前已有仓位或订单；请先平仓，之后的新仓位才会自动管理。", latestSide, latestQuantity));
            }
            else
            {
                monitorStatus = string.Format("Monitoring: {0} | {1}", account.Name, instrument.FullName);
                Log("[参数已更新] 新的风险金额仅用于下一轮新开仓；当前保护单价格和数量不因参数编辑而改变。");
            }

            lastStatusMessage = "Monitoring active";
            SaveSettings();
            PublishSnapshot();
            message = string.Format("账户={0} | 合约={1} | 初始止损金额={2:F2} | 初始止盈金额={3:F2} | BE偏移={4} ticks。后台监控独立于窗口运行。",
                account.Name, instrument.FullName, stopLossRiskAmount, takeProfitTargetAmount, breakevenOffsetTicks);
            return true;
        }

        public bool SubmitMarketEntry(bool buy, int quantity, double tp1Price, out string message)
        {
            message = string.Empty;
            if (!configured || account == null || instrument == null)
            {
                message = "请先选择账户和合约；监控会在选择完成后自动启动。";
                return false;
            }
            if (flatAllBusy)
            {
                message = "Flat All 正在等待平仓结果，暂时禁止新的市价入场。";
                return false;
            }
            if (quantity <= 0 || quantity > 1000)
            {
                message = "数量必须在 1 到 1000 之间。";
                return false;
            }

            MarketPosition side;
            int currentQuantity;
            double averagePrice;
            ReadPosition(account, instrument, out side, out currentQuantity, out averagePrice);

            // TP1 只在建仓（从空仓开新仓）时使用；已有持仓属于加仓，不建新 bracket，TP1 忽略。
            double normalizedTp1 = 0;
            if (tp1Price > 0)
            {
                if (currentQuantity > 0)
                {
                    Log("[TP1 忽略] 当前已有持仓（非建仓），TP1 只在建仓时提交，本次不记录。");
                }
                else if (!IsValidPrice(tp1Price))
                {
                    message = "TP1 价格无效。";
                    return false;
                }
                else
                {
                    normalizedTp1 = RoundToTick(tp1Price);
                }
            }

            // 建仓数量按 ticket 的下单量记录（仅空仓建仓时有效；加仓不建新 bracket）。
            pendingEntryQuantity = currentQuantity > 0 ? 0 : quantity;

            OrderAction action;
            if (buy)
                action = side == MarketPosition.Short ? OrderAction.BuyToCover : OrderAction.Buy;
            else
                action = side == MarketPosition.Long ? OrderAction.Sell : OrderAction.SellShort;

            string orderName = "PM" + instanceToken + "ENTRY" + (++ticketSequence).ToString("000");
            try
            {
                Order order = account.CreateOrder(instrument, action, OrderType.Market, OrderEntry.Manual,
                    TimeInForce.Day, quantity, 0, 0, string.Empty, orderName, Core.Globals.MaxDate, null);
                if (order == null)
                    throw new InvalidOperationException("CreateOrder 返回 null。");

                pendingTp1Price = normalizedTp1;
                pendingEntryOrder = order;
                pendingEntryOrderUtc = DateTime.Now;
                account.Submit(new Order[] { order });

                // 下单成功：推进计数，UI 据此清空 TP1 价格输入框。
                tp1InputResetToken++;
                PublishSnapshot();

                if (normalizedTp1 > 0)
                    message = string.Format("已提交 {0} Market x {1}，账户={2}，合约={3}，名称={4}；TP1 价格={5}，数量={6}（开仓成交后随 bracket 一起提交）。",
                        action, quantity, account.Name, instrument.FullName, orderName, normalizedTp1, (quantity + 1) / 2);
                else
                    message = string.Format("已提交 {0} Market x {1}，账户={2}，合约={3}，名称={4}。等待成交回报后自动建立/同步 SL/TP。",
                        action, quantity, account.Name, instrument.FullName, orderName);
                Log("[Order Ticket] " + message);
                return true;
            }
            catch (Exception ex)
            {
                pendingTp1Price = 0;
                pendingEntryQuantity = 0;
                pendingEntryOrder = null;
                message = "市价单提交失败：" + ex.Message;
                Log("[Order Ticket 错误] " + message);
                return false;
            }
        }

        public bool ExecuteFlatAll(out string message)
        {
            message = string.Empty;
            if (!configured || account == null || instrument == null)
            {
                message = "请先选择账户和合约；监控会自动启动。";
                return false;
            }
            if (flatAllBusy)
            {
                message = "上一张 Flat All 市价单仍在等待终态，不会重复提交第二张市价单。";
                return false;
            }
            if (flatAllCloseOrder != null && IsActiveOrPendingState(flatAllCloseOrder.OrderState))
            {
                message = string.Format("上一张平仓单仍为 {0}，OrderId={1}。请等待其 Filled / Rejected / Cancelled 后再重试。",
                    flatAllCloseOrder.OrderState, flatAllCloseOrder.OrderId);
                return false;
            }

            MarketPosition side;
            int quantity;
            double averagePrice;
            ReadPosition(account, instrument, out side, out quantity, out averagePrice);

            if (side == MarketPosition.Flat || quantity <= 0)
            {
                try
                {
                    account.CancelAllOrders(instrument);
                    flatAllStatus = "No position: CancelAllOrders request sent (not waiting for cancel confirmations).";
                    lastStatusMessage = "当前无仓位，已请求取消该合约全部挂单。";
                    Log(string.Format("[Flat All 无仓位] 已调用 Account.CancelAllOrders：账户={0} | 合约={1}。不等待撤单结果。",
                        account.Name, instrument.FullName));
                    PublishSnapshot();
                    message = "当前无仓位；已请求取消该合约的所有活动订单，不等待撤单确认。";
                    return true;
                }
                catch (Exception ex)
                {
                    message = "无仓位撤单请求失败：" + ex.Message;
                    Log("[Flat All 错误] " + message);
                    return false;
                }
            }

            flatAllBusy = true;
            flatAllFilledHandled = false;
            flatAllSequence++;
            flatAllCloseOrderName = "PM" + instanceToken + "FA" + flatAllSequence.ToString("000");
            flatAllSubmitTime = DateTime.Now;
            flatAllInitializedCancelRequested = false;
            flatAllInitializedTimeoutLogged = false;
            flatAllStatus = string.Format("Submitting reverse market order: {0} {1}", side, quantity);
            lastStatusMessage = "等待反向市价单成交确认。此阶段不会先撤销任何挂单。";

            OrderAction closeAction = side == MarketPosition.Long ? OrderAction.Sell : OrderAction.BuyToCover;
            try
            {
                Order closeOrder = account.CreateOrder(instrument, closeAction, OrderType.Market, OrderEntry.Manual,
                    TimeInForce.Day, quantity, 0, 0, string.Empty, flatAllCloseOrderName, Core.Globals.MaxDate, null);
                if (closeOrder == null)
                    throw new InvalidOperationException("CreateOrder 返回 null。");

                flatAllCloseOrder = closeOrder;
                account.Submit(new Order[] { closeOrder });
                flatAllStatus = string.Format("Close order submitted: {0} | {1} x {2} | {3}",
                    closeOrderNameForDisplay(), closeAction, quantity, closeOrder.OrderState);
                message = string.Format("已提交反向市价单 {0} x {1}。只有收到 Filled 后才会调用 CancelAllOrders。",
                    closeAction, quantity);
                Log("[Flat All 平仓单已提交] " + message + " 名称=" + flatAllCloseOrderName);
                watchdog.Start();
                PublishSnapshot();
                return true;
            }
            catch (Exception ex)
            {
                flatAllBusy = false;
                flatAllCloseOrder = null;
                flatAllCloseOrderName = null;
                flatAllStatus = "Submit failed - retry available";
                message = "反向市价单创建/提交失败，按钮已恢复，可重新尝试：" + ex.Message;
                Log("[Flat All 提交失败] " + message);
                PublishSnapshot();
                return false;
            }
        }

        private string closeOrderNameForDisplay()
        {
            return flatAllCloseOrderName ?? string.Empty;
        }

        // 面板按钮入口：按字面意思执行 —— 即使当前止损比保本更有利，也把它挪到保本。
        public bool MoveStopToBreakeven(out string message)
        {
            return MoveStopToBreakeven(true, out message);
        }

        // allowLoosen = false 只用于 TP1 自动保本：只在能收紧时动手，不把更有利的止损拉回保本。
        internal bool MoveStopToBreakeven(bool allowLoosen, out string message)
        {
            message = string.Empty;
            if (!configured || account == null || instrument == null)
            {
                message = "请先启动账户/合约监控。";
                return false;
            }
            if (flatAllBusy)
            {
                message = "Flat All 正在执行，暂不允许推保本。";
                return false;
            }
            if (!isManagingPosition)
            {
                message = "当前没有由本 AddOn 管理的持仓。启动前已有的仓位不会被接管。";
                return false;
            }

            MarketPosition side;
            int quantity;
            double averagePrice;
            ReadPosition(account, instrument, out side, out quantity, out averagePrice);
            if (side == MarketPosition.Flat || quantity <= 0 || side != managedSide)
            {
                message = "账户当前持仓为空或方向与本 AddOn 管理方向不一致。";
                return false;
            }

            double tickSize = instrument.MasterInstrument.TickSize;
            double targetStopPrice = side == MarketPosition.Long
                ? instrument.MasterInstrument.RoundToTickSize(averagePrice + breakevenOffsetTicks * tickSize)
                : instrument.MasterInstrument.RoundToTickSize(averagePrice - breakevenOffsetTicks * tickSize);

            double marketPrice = side == MarketPosition.Long ? lastBid : lastAsk;
            if (!IsValidPrice(marketPrice))
            {
                message = "尚未取得有效 Bid/Ask 行情；请确认该合约有实时行情订阅后再试。";
                return false;
            }
            if (side == MarketPosition.Long && targetStopPrice >= marketPrice)
            {
                message = string.Format("目标止损 {0} 必须低于当前 Bid {1}。", targetStopPrice, marketPrice);
                return false;
            }
            if (side == MarketPosition.Short && targetStopPrice <= marketPrice)
            {
                message = string.Format("目标止损 {0} 必须高于当前 Ask {1}。", targetStopPrice, marketPrice);
                return false;
            }

            List<Order> stops = new List<Order>();
            bool foundOurStop = false;
            bool foundPendingStop = false;
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOurOrder(order) || order.Name != stopOrderName)
                    continue;
                if (order.OrderType != OrderType.StopMarket && order.OrderType != OrderType.StopLimit)
                    continue;
                if (!IsCorrectExitOrderForSide(order, side))
                    continue;

                foundOurStop = true;
                if (!IsChangeableState(order.OrderState))
                {
                    if (IsActiveOrPendingState(order.OrderState))
                        foundPendingStop = true;
                    continue;
                }

                // allowLoosen = true：不看当前价是否更有利，一律挪到保本（按钮的字面意思）。
                // allowLoosen = false：只在目标价能收紧保护时才改，避免自动逻辑把好止损改差。
                if (!allowLoosen)
                {
                    if (side == MarketPosition.Long && targetStopPrice <= order.StopPrice)
                        continue;
                    if (side == MarketPosition.Short && targetStopPrice >= order.StopPrice)
                        continue;
                }

                stops.Add(order);
            }

            if (stops.Count == 0)
            {
                if (foundPendingStop)
                    message = "本 AddOn 止损单正在提交、改单或撤单过程中，请等待状态确认。";
                else if (!foundOurStop)
                    message = "没有找到本 AddOn 当前的活动止损单。";
                else if (!allowLoosen)
                    message = "当前止损已处于目标价或更有利的位置，自动保本不改动它。";
                else
                    message = "没有可改价的止损单。";
                return false;
            }

            if (!AllowOrderOperation())
            {
                message = "自动订单操作频率过高，本次未提交止损改价，请稍后重试。";
                return false;
            }

            try
            {
                // 记录本次是否"放宽"了保护：把止损从更有利的位置移回保本属于放宽，日志里要说清楚。
                bool loosening = false;
                foreach (Order order in stops)
                {
                    if (side == MarketPosition.Long ? targetStopPrice < order.StopPrice : targetStopPrice > order.StopPrice)
                        loosening = true;
                }

                foreach (Order order in stops)
                    order.StopPriceChanged = targetStopPrice;
                account.Change(stops.ToArray());

                // 不改写 managedStopPrice：等账户确认后再由 CaptureConfirmedManagedPrice 记录新价。
                // 若改单被拒，记忆价仍是旧的真实工作价，不会去和经纪商互相覆盖。

                // 同时把止盈腿的"期望价"刷新为它当前实盘工作价。
                // 若沿用旧值（建仓时的初始止盈价），接下来 4 秒守护窗口内任何一次 TP 订单事件
                // 都会被判成"与已确认价不一致"，把用户手动改过的止盈价改回开仓价（v13.8 修复）。
                Order liveTargetLeg = FindOurLeg(targetOrderName, side);
                if (liveTargetLeg != null && IsValidPrice(liveTargetLeg.LimitPrice))
                    expectedTargetPrice = RoundToTick(liveTargetLeg.LimitPrice);
                else if (IsValidPrice(managedTargetPrice))
                    expectedTargetPrice = managedTargetPrice;

                expectedStopPrice = targetStopPrice;
                ArmPriceGuard();
                message = string.Format("已提交 {0} 张止损改单，目标价={1}；只修改 StopPrice，不改变数量和止盈价格。等待账户确认。",
                    stops.Count, targetStopPrice);
                if (loosening)
                    message += " 注意：本次把止损从更有利的位置移回保本，保护幅度变大。";
                Log("[Move to BE] " + message);
                return true;
            }
            catch (Exception ex)
            {
                message = "止损改单提交失败：" + ex.Message;
                Log("[Move to BE 错误] " + message);
                return false;
            }
        }

        public PositionManagerSnapshot GetSnapshot()
        {
            PositionManagerSnapshot snapshot = new PositionManagerSnapshot();
            snapshot.IsConfigured = configured;
            snapshot.FlatAllBusy = flatAllBusy;
            snapshot.CanChangeSelection = !configured || (!flatAllBusy && latestQuantity <= 0 && !HasActiveOurExitLegs());
            snapshot.MonitorStatus = monitorStatus;

            // v13.9：去掉 Avg 显示，改为 "方向 手数 | PnL: 金额"（PnL 用立刻平仓价）。
            if (!configured)
            {
                snapshot.PositionHeadText = "No account / instrument selected";
                snapshot.PositionPnlText = string.Empty;
                snapshot.PositionPnlTone = 0;
                snapshot.PositionText = snapshot.PositionHeadText;
            }
            else
            {
                string head = string.Format("{0}  {1} contracts", latestSide, latestQuantity);
                snapshot.PositionHeadText = head;

                if (latestQuantity <= 0 || latestSide == MarketPosition.Flat)
                {
                    // 空仓：显示 $0，中性色（用户确认口径）。
                    snapshot.PositionPnlText = "$0";
                    snapshot.PositionPnlTone = 0;
                }
                else
                {
                    double markPrice;
                    double floatingPnl;
                    if (TryGetMarkPrice(latestSide, out markPrice) &&
                        TryComputeExitPnl(latestSide, latestQuantity, latestAveragePrice, markPrice, out floatingPnl))
                    {
                        int pnlTone;
                        snapshot.PositionPnlText = FormatPnlMoney(floatingPnl, out pnlTone);
                        snapshot.PositionPnlTone = pnlTone;
                    }
                    else
                    {
                        snapshot.PositionPnlText = "--";
                        snapshot.PositionPnlTone = 0;
                    }
                }

                snapshot.PositionText = snapshot.PositionHeadText + "  |  PnL: " + snapshot.PositionPnlText;
            }

            snapshot.BracketLegs = GetBracketLegs();
            snapshot.BracketText = GetBracketSummary();
            snapshot.FlatAllText = flatAllStatus + (string.IsNullOrEmpty(lastStatusMessage) ? string.Empty : "\n" + lastStatusMessage);
            snapshot.StopLossRiskAmount = stopLossRiskAmount;
            snapshot.TakeProfitTargetAmount = takeProfitTargetAmount;
            snapshot.BreakevenOffsetTicks = breakevenOffsetTicks;
            snapshot.ActiveAccountName = account == null ? string.Empty : account.Name;
            snapshot.ActiveInstrumentName = instrument == null ? string.Empty : instrument.FullName;
            snapshot.Tp1InputResetToken = tp1InputResetToken;
            return snapshot;
        }

        public IList<string> GetRecentLogs()
        {
            lock (recentLogs)
                return recentLogs.ToList();
        }

        public void Log(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + message;
            lock (recentLogs)
            {
                recentLogs.Enqueue(line);
                while (recentLogs.Count > 100)
                    recentLogs.Dequeue();
            }

            try
            {
                NinjaTrader.Code.Output.Process(message, PrintTo.OutputTab1);
            }
            catch
            {
            }

            try
            {
                Action<string> handler = LogAdded;
                if (handler != null)
                    handler(line);
            }
            catch
            {
            }
        }

        private void TryLogSafe(string message)
        {
            try
            {
                Log(message);
            }
            catch
            {
            }
        }

        // 纯限流：不做任何"暂停/锁定"，只是丢弃超额请求，避免异常风暴。
        private bool AllowOrderOperation()
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddSeconds(-60);
                orderOpTimestamps.RemoveAll(t => t < cutoff);
                if (orderOpTimestamps.Count >= MaxOrderOperationsPerMinute)
                {
                    TryLogSafe("[频率限制] 60 秒内自动改单/补单请求已达 " + MaxOrderOperationsPerMinute +
                        " 次，本次请求被跳过。若频繁出现，请检查 Orders 标签是否有反复被拒的保护单。");
                    return false;
                }

                orderOpTimestamps.Add(DateTime.UtcNow);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------
        // 行情
        // ------------------------------------------------------------------
        private void SubscribeMarketData()
        {
            if (instrument == null || marketDataSubscribed)
                return;

            try
            {
                Instrument marketInstrument = instrument;
                if (marketInstrument.Dispatcher != null && !marketInstrument.Dispatcher.HasShutdownStarted)
                {
                    marketInstrument.Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            marketInstrument.MarketData.Update += OnMarketDataUpdate;
                        }
                        catch (Exception ex)
                        {
                            TryLogSafe("[行情订阅警告] " + ex.Message);
                        }
                    });
                    marketDataSubscribed = true;
                    if (marketInstrument.MarketData.Bid != null)
                        lastBid = marketInstrument.MarketData.Bid.Price;
                    if (marketInstrument.MarketData.Ask != null)
                        lastAsk = marketInstrument.MarketData.Ask.Price;
                }
            }
            catch (Exception ex)
            {
                Log("[行情订阅警告] 无法订阅 Bid/Ask：" + ex.Message);
            }
        }

        private void UnsubscribeAccountAndMarketData()
        {
            try
            {
                if (account != null)
                {
                    account.PositionUpdate -= OnAccountPositionUpdate;
                    account.OrderUpdate -= OnAccountOrderUpdate;
                    account.ExecutionUpdate -= OnAccountExecutionUpdate;
                }
            }
            catch
            {
            }

            if (instrument != null && marketDataSubscribed)
            {
                Instrument oldInstrument = instrument;
                try
                {
                    if (oldInstrument.Dispatcher != null && !oldInstrument.Dispatcher.HasShutdownStarted)
                        oldInstrument.Dispatcher.InvokeAsync(() => oldInstrument.MarketData.Update -= OnMarketDataUpdate);
                }
                catch
                {
                }
            }

            marketDataSubscribed = false;
        }

        private void OnMarketDataUpdate(object sender, MarketDataEventArgs e)
        {
            try
            {
                if (e == null || instrument == null || e.Instrument == null || e.Instrument.FullName != instrument.FullName)
                    return;

                bool quoteChanged = false;
                if (e.MarketDataType == MarketDataType.Bid)
                {
                    if (lastBid != e.Price)
                    {
                        lastBid = e.Price;
                        quoteChanged = true;
                    }
                }
                else if (e.MarketDataType == MarketDataType.Ask)
                {
                    if (lastAsk != e.Price)
                    {
                        lastAsk = e.Price;
                        quoteChanged = true;
                    }
                }

                // v13.9：持仓时让面板的 PnL 随 Bid/Ask 变化刷新（节流 ≤ 5 次/秒；
                // 仅当面板已订阅且确实有持仓时才做，空仓 / 面板关闭时不产生任何额外开销）。
                if (!quoteChanged || !configured || latestQuantity <= 0 || SnapshotUpdated == null)
                    return;

                DateTime now = DateTime.UtcNow;
                if ((now - lastPnlRefreshUtc).TotalMilliseconds < PnlRefreshIntervalMs)
                    return;

                lastPnlRefreshUtc = now;
                PostToDispatcher(PublishSnapshot);
            }
            catch (Exception ex)
            {
                TryLogSafe("[行情回调异常] " + ex.Message);
            }
        }

        private void OnAccountPositionUpdate(object sender, PositionEventArgs e)
        {
            try
            {
                if (e == null || e.Position == null || e.Position.Instrument == null || instrument == null ||
                    e.Position.Instrument.FullName != instrument.FullName)
                    return;

                // PositionEventArgs 的 MarketPosition / Quantity 是该事件的权威值；
                // 此刻 Account.Positions 可能尚未更新，因此直接使用事件值。
                MarketPosition side = e.MarketPosition;
                int quantity = side == MarketPosition.Flat ? 0 : Math.Abs(e.Quantity);
                double averagePrice = e.AveragePrice;

                PostToDispatcher(() => ProcessPositionSnapshot(side, averagePrice, quantity));
            }
            catch (Exception ex)
            {
                TryLogSafe("[持仓回调异常] " + ex.Message);
            }
        }

        private void OnAccountOrderUpdate(object sender, OrderEventArgs e)
        {
            try
            {
                if (e == null || e.Order == null || e.Order.Instrument == null || instrument == null ||
                    e.Order.Instrument.FullName != instrument.FullName)
                    return;

                Order order = e.Order;
                PostToDispatcher(() => ProcessOrderUpdate(order));
            }
            catch (Exception ex)
            {
                TryLogSafe("[订单回调异常] " + ex.Message);
            }
        }

        private void OnAccountExecutionUpdate(object sender, ExecutionEventArgs e)
        {
            try
            {
                if (e == null || e.Execution == null || e.Execution.Instrument == null || instrument == null ||
                    e.Execution.Instrument.FullName != instrument.FullName)
                    return;

                Execution execution = e.Execution;
                string text = string.Format("[成交回报] {0} {1} @ {2} | Order={3}",
                    execution.Order == null ? "Execution" : execution.Order.OrderAction.ToString(),
                    execution.Quantity, execution.Price, execution.Order == null ? "(no order ref)" : execution.Order.Name);
                PostToDispatcher(() => Log(text));
            }
            catch (Exception ex)
            {
                TryLogSafe("[成交回调异常] " + ex.Message);
            }
        }

        private void PostToDispatcher(Action action)
        {
            if (disposed || dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            // 所有后台处理必须在 try/catch 内执行：逃逸到 NT8 顶层就是反复弹出的错误对话框。
            try
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        TryLogSafe("[后台处理异常] " + ex.Message);
                    }
                }), DispatcherPriority.Normal);
            }
            catch (Exception ex)
            {
                TryLogSafe("[调度失败] " + ex.Message);
            }
        }

        private void LogPositionIfChanged(string reason, MarketPosition side, int quantity, double averagePrice)
        {
            string signature = side + "|" + quantity + "|" + averagePrice.ToString("0.########");
            if (string.Equals(signature, lastLoggedPositionSignature, StringComparison.Ordinal))
                return;

            lastLoggedPositionSignature = signature;
            Log(string.Format("[持仓快照/{0}] {1} x {2} Avg={3}", reason, side, quantity, averagePrice));
        }

        // ------------------------------------------------------------------
        // 核心状态机
        // ------------------------------------------------------------------
        private void ProcessPositionSnapshot(MarketPosition side, double averagePrice, int quantity)
        {
            if (!configured || disposed)
                return;

            if (side == MarketPosition.Flat || quantity <= 0)
            {
                side = MarketPosition.Flat;
                quantity = 0;
            }
            else
            {
                quantity = Math.Abs(quantity);
            }

            latestSide = side;
            latestQuantity = quantity;
            latestAveragePrice = averagePrice;

            if (suppressBracketUntilFlat)
            {
                if (side == MarketPosition.Flat)
                {
                    suppressBracketUntilFlat = false;
                    ResetManagedCycleState();
                    lastObservedSide = MarketPosition.Flat;
                    flatObservedSince = DateTime.MinValue;
                    Log("[Flat All] 已观察到真实空仓快照，解除 bracket 创建抑制。下一次新开仓将正常管理。");
                }
                PublishSnapshot();
                return;
            }

            if (flatAllBusy)
            {
                if (side == MarketPosition.Flat)
                {
                    ResetManagedCycleState();
                    lastObservedSide = MarketPosition.Flat;
                }
                PublishSnapshot();
                return;
            }

            if (side == MarketPosition.Flat)
            {
                // 防止中间态 Flat 把管理周期误判结束：必须由看门狗用权威持仓再确认一次。
                if (isManagingPosition || pendingBracketCreation || bracketIssuedForCurrentPosition)
                {
                    if (flatObservedSince == DateTime.MinValue)
                    {
                        flatObservedSince = DateTime.Now;
                        watchdog.Start();
                        Log("[空仓待确认] 收到 Flat 持仓事件；等待权威账户快照稳定后再结束管理周期，不重建保护单。");
                    }
                    PublishSnapshot();
                    return;
                }

                lastObservedSide = MarketPosition.Flat;
                PublishSnapshot();
                return;
            }

            // 收到非 Flat 的权威快照，取消"待确认空仓"。
            flatObservedSince = DateTime.MinValue;

            if (pendingBracketCreation)
            {
                pendingBracketSide = side;
                pendingBracketQuantity = quantity;
                pendingBracketAveragePrice = averagePrice;
                lastObservedSide = side;
                TryCreatePendingBracket();
                PublishSnapshot();
                return;
            }

            if (isManagingPosition)
            {
                if (side != managedSide)
                {
                    StartNewCycleAfterReversal(side, averagePrice, quantity);
                    PublishSnapshot();
                    return;
                }

                // 同方向的数量变化：只同步数量，价格完全不动。
                lastObservedSide = side;
                SynchronizeOwnedBracketQuantity(side, quantity);
                SynchronizeTp1Quantity(side, quantity);
                EnsureManagedBracketCoverage(side, quantity, "position quantity update");
                PublishSnapshot();
                return;
            }

            bool isNewCycle = lastObservedSide == MarketPosition.Flat || lastObservedSide != side;
            if (isNewCycle)
            {
                // 结构性闸门：同一个持仓周期内绝不重复按均价计算保护价。
                if (bracketIssuedForCurrentPosition)
                {
                    Log("[保护单不重建] 本持仓周期已经创建过保护单且未确认平仓，不会再按开仓均价重新计算止损/止盈。若保护单已丢失，请在 Orders 标签手动处理。");
                    lastObservedSide = side;
                    PublishSnapshot();
                    return;
                }

                pendingBracketCreation = true;
                pendingBracketSide = side;
                pendingBracketQuantity = quantity;
                pendingBracketAveragePrice = averagePrice;
                lastObservedSide = side;
                TryCreatePendingBracket();
            }
            else
            {
                // 启动前既存仓位，不接管。
            }

            PublishSnapshot();
        }

        private void StartNewCycleAfterReversal(MarketPosition side, double averagePrice, int quantity)
        {
            Log(string.Format("[方向反转] 账户方向 {0} -> {1}；结束本轮保护并准备新的 bracket。", managedSide, side));

            pendingBracketCreation = true;
            pendingBracketSide = side;
            pendingBracketQuantity = quantity;
            pendingBracketAveragePrice = averagePrice;
            isManagingPosition = false;
            lastObservedSide = side;

            // 只有确认过方向反转（等价于旧仓位已结束）才允许重新计算初始价格。
            bracketIssuedForCurrentPosition = false;
            CancelAllOwnedBracketOrders();
            TryCreatePendingBracket();
        }

        private void ProcessOrderUpdate(Order order)
        {
            if (!configured || order == null)
                return;

            bool ourOrder = IsOurOrder(order);
            bool isFlatAllOrder = !string.IsNullOrEmpty(flatAllCloseOrderName) && order.Name == flatAllCloseOrderName;
            if (!ourOrder && !isFlatAllOrder)
            {
                // 入场单：只做可见性与残留清理，不创建、不修改、不撤销任何订单。
                if (!string.IsNullOrEmpty(order.Name) &&
                    order.Name.StartsWith("PM" + instanceToken + "ENTRY", StringComparison.Ordinal))
                    HandleEntryOrderUpdate(order);
                return;
            }

            Log(string.Format("[订单状态] {0} | {1} | Qty={2} Filled={3} Stop={4} Limit={5} Id={6}",
                order.Name, order.OrderState, order.Quantity, order.Filled, order.StopPrice, order.LimitPrice, order.OrderId));

            if (isFlatAllOrder)
            {
                flatAllCloseOrder = order;
                if (order.OrderState == OrderState.Filled)
                {
                    HandleFlatAllFilled();
                    return;
                }
                if (order.OrderState == OrderState.Rejected || order.OrderState == OrderState.Cancelled)
                {
                    HandleFlatAllFailure(order.OrderState, order.Filled);
                    return;
                }
                PublishSnapshot();
                return;
            }

            // 自愈：手动改单后 OCO 标识可能变化，登记新标识，保证后续仍命中同一批订单。
            if (!string.IsNullOrEmpty(order.Oco) && !ownedOcoIds.Contains(order.Oco))
            {
                ownedOcoIds.Add(order.Oco);
                Log("[OCO 链接更新] 订单 " + order.Name + " 的 OCO 标识已变化（常见于手动改单），已接管新标识=" + order.Oco + "。");
            }

            TrackCurrentBracketOrderReference(order);

            // 价格守护优先：窗口期内若价格被改回旧值，先纠正，不写记忆价。
            if (RunPriceGuard(order))
            {
                PublishSnapshot();
                return;
            }

            CaptureConfirmedManagedPrice(order);

            // 退出腿进入 Filled / PartFilled：记录时间戳（静默窗口内不把"腿已终态"误报成"腿缺失"）。
            // v13.13：PartFilled 也要记 —— 部分成交同样意味着成交事件可能早于持仓快照；
            // 只记 Filled 时，TP1 部分成交那一拍会把主 TP 从 3 误算成 4（旧快照 6 − TP1 剩余 2）。
            if ((order.OrderState == OrderState.Filled || order.OrderState == OrderState.PartFilled) &&
                (order.Name == stopOrderName || order.Name == targetOrderName || order.Name == tp1OrderName))
                lastExitFillUtc = DateTime.Now;

            // TP1 成交 → 排队自动保本（延迟执行，见 ArmAutoBreakevenAfterTp1）。
            if (order.Name == tp1OrderName && order.OrderState == OrderState.Filled)
                ArmAutoBreakevenAfterTp1();

            // v13.11：主 TP 分成 TP + TP1 两份后，TP 成交不会再清空仓位（剩下的归 TP1）。
            // 只有止损腿 Filled 才意味着仓位被吃干净 → 由方法内部判断后立即撤掉独立挂着的 TP1。
            if ((order.Name == stopOrderName || order.Name == targetOrderName) && order.OrderState == OrderState.Filled)
                CancelTp1AfterPositionClosed(order);

            if (order.OrderState == OrderState.Rejected)
            {
                if (order.Name == stopOrderName && !stopLegRepairBlocked)
                {
                    stopLegRepairBlocked = true;
                    Log("[严重风险警告] 止损单被拒绝：" + order.Name + "。本持仓周期内不再自动补止损，避免循环重发同一张无效订单。请立即检查持仓与 Orders 标签。");
                }
                else if (order.Name == targetOrderName && !targetLegRepairBlocked)
                {
                    targetLegRepairBlocked = true;
                    Log("[严重风险警告] 止盈单被拒绝：" + order.Name + "。本持仓周期内不再自动补止盈。");
                }
            }

            // 根据最新权威持仓核对数量（只改数量）。
            MarketPosition side;
            int quantity;
            double averagePrice;
            ReadPosition(account, instrument, out side, out quantity, out averagePrice);
            LogPositionIfChanged("OrderUpdate/" + order.OrderState, side, quantity, averagePrice);
            ProcessPositionSnapshot(side, averagePrice, quantity);
        }

        // 入场单的可观测性：只打「终态」与「成交」，正常路径不刷屏（避免每张单刷 4~5 行）。
        // 这里不执行任何订单动作 —— 不建单、不改单、不撤单，只清掉本地的待建仓残留。
        private void HandleEntryOrderUpdate(Order order)
        {
            if (order == null)
                return;

            if (order.OrderState == OrderState.Filled)
            {
                Log(string.Format("[入场单成交] {0} | {1}/{2} 手", order.Name, order.Filled, order.Quantity));
                return;
            }

            if (order.OrderState == OrderState.Rejected)
                ClearPendingEntry(order, "被拒绝");
            else if (order.OrderState == OrderState.Cancelled)
                ClearPendingEntry(order, "被撤销");
        }

        // 按「市价单全成或全拒」的前提，只处理 Filled == 0 的终态。
        // 部分成交后剩余被撤不在处理范围：此时 bracket 已按下单量建好，剩余量由手数同步收敛。
        private void ClearPendingEntry(Order order, string stateText)
        {
            if (order == null || order.Filled > 0)
                return;

            if (pendingEntryOrder != null && pendingEntryOrder.Name != order.Name)
                return;   // 不是本次待建仓的那张入场单

            pendingEntryQuantity = 0;
            pendingEntryOrder = null;
            pendingEntryOrderUtc = DateTime.MinValue;

            Log(string.Format("[入场单{0}] {1} | {2} 手 | 本次未建仓，已清除待建仓数量。"
                + "请检查下单参数与账户状态；本程序不会因此创建任何保护单。",
                stateText, order.Name, order.Quantity));
        }

        private void TrackCurrentBracketOrderReference(Order order)
        {
            if (order == null || !IsOurOrder(order))
                return;

            if (order.Name == stopOrderName)
            {
                if (activeStopOrder == null || activeStopOrder == order ||
                    IsTerminalState(activeStopOrder.OrderState) || IsActiveOrPendingState(order.OrderState))
                    activeStopOrder = order;

                if (!string.IsNullOrEmpty(order.Oco) && ownedOcoIds.Contains(order.Oco))
                    activeOcoId = order.Oco;
            }
            else if (order.Name == targetOrderName)
            {
                if (activeTargetOrder == null || activeTargetOrder == order ||
                    IsTerminalState(activeTargetOrder.OrderState) || IsActiveOrPendingState(order.OrderState))
                    activeTargetOrder = order;
            }
            else if (order.Name == tp1OrderName)
            {
                if (activeTp1Order == null || activeTp1Order == order ||
                    IsTerminalState(activeTp1Order.OrderState) || IsActiveOrPendingState(order.OrderState))
                    activeTp1Order = order;
            }
        }

        // 记录经纪商确认后的工作价。价格守护窗口内的偏离不写入，交给守护纠正。
        private void CaptureConfirmedManagedPrice(Order order)
        {
            if (order == null || !IsOurOrder(order) || !IsChangeableState(order.OrderState))
                return;
            if (instrument == null || instrument.MasterInstrument == null)
                return;

            if (order.Name == stopOrderName &&
                (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit) &&
                IsValidPrice(order.StopPrice))
            {
                if (Math.Abs(managedStopPrice - order.StopPrice) > PriceTolerance())
                {
                    managedStopPrice = RoundToTick(order.StopPrice);
                    Log(string.Format("[记忆止损价格] 已确认当前止损价={0}。数量同步与补腿都使用该价，不会重新按均价计算。", managedStopPrice));
                }
            }
            else if (order.Name == targetOrderName && order.OrderType == OrderType.Limit &&
                IsValidPrice(order.LimitPrice))
            {
                if (Math.Abs(managedTargetPrice - order.LimitPrice) > PriceTolerance())
                {
                    managedTargetPrice = RoundToTick(order.LimitPrice);
                    Log(string.Format("[记忆止盈价格] 已确认当前止盈价={0}。", managedTargetPrice));
                }
            }
        }

        // ------------------------------------------------------------------
        // 价格守护
        // ------------------------------------------------------------------
        private bool IsPriceGuardActive
        {
            get { return DateTime.UtcNow < priceGuardUntilUtc; }
        }

        private void ArmPriceGuard()
        {
            priceGuardUntilUtc = DateTime.UtcNow.AddSeconds(PriceGuardWindowSeconds);
            priceGuardCorrections = 0;
        }

        // 返回 true 表示本次已接管该订单（已提交纠正改单或决定放弃），调用方不再写记忆价。
        private bool RunPriceGuard(Order order)
        {
            if (!IsPriceGuardActive || !IsOurOrder(order) || !IsChangeableState(order.OrderState))
                return false;
            if (instrument == null || instrument.MasterInstrument == null)
                return false;

            double expected;
            double actual;

            if (order.Name == stopOrderName && (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit))
            {
                expected = expectedStopPrice;
                actual = order.StopPrice;
            }
            else if (order.Name == targetOrderName && order.OrderType == OrderType.Limit)
            {
                expected = expectedTargetPrice;
                actual = order.LimitPrice;
            }
            else
            {
                return false;
            }

            if (!IsValidPrice(expected) || !IsValidPrice(actual))
                return false;
            if (Math.Abs(actual - expected) <= PriceTolerance())
                return false;

            Log(string.Format("[价格守护] {0} 的工作价 {1} 与数量同步前的已确认价 {2} 不一致（疑似改单被旧价格重建）。",
                order.Name, actual, expected));

            if (priceGuardCorrections >= MaxPriceGuardCorrections)
            {
                Log("[价格守护] 本窗口已纠正 " + MaxPriceGuardCorrections + " 次，停止继续纠正以免与经纪商互相覆盖。请在 Orders 标签手动核对该保护单。");
                priceGuardUntilUtc = DateTime.MinValue;
                return true;
            }

            if (!AllowOrderOperation())
                return true;

            priceGuardCorrections++;
            try
            {
                if (order.Name == stopOrderName)
                    order.StopPriceChanged = expected;
                else
                    order.LimitPriceChanged = expected;

                account.Change(new Order[] { order });
                Log(string.Format("[价格守护] 已提交价格恢复改单：{0} -> {1}。", order.Name, expected));
            }
            catch (Exception ex)
            {
                Log("[价格守护] 恢复改单失败：" + ex.Message);
            }

            return true;
        }

        // ------------------------------------------------------------------
        // 数量同步：只改数量 + 显式保留当前已确认价格
        // ------------------------------------------------------------------
        // v13.11：当前仍在活动/过渡中的 TP1 还剩多少手（Quantity − Filled）；没有 TP1 时返回 0。
        // 主 TP 的期望剩余数量 = 持仓 − 这个值。TP1 被拒 / 被撤 / 全部成交后它归零，
        // 主 TP 会自动补回全部持仓（例如 TP1 被拒时 3 → 6）。
        private int GetActiveTp1RemainingQuantity()
        {
            Order tp1 = null;
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (order.Name != tp1OrderName || !IsActiveOrPendingState(order.OrderState))
                    continue;
                tp1 = order;
                break;
            }

            // 兜底：刚 CreateOrder、账户快照还没列出来时，用本实例记住的 TP1 引用。
            if (tp1 == null && activeTp1Order != null && activeTp1Order.Name == tp1OrderName &&
                IsActiveOrPendingState(activeTp1Order.OrderState))
                tp1 = activeTp1Order;

            if (tp1 == null)
                return 0;

            int remaining = tp1.Quantity - tp1.Filled;
            return remaining > 0 ? remaining : 0;
        }

        private void SynchronizeOwnedBracketQuantity(MarketPosition side, int positionQuantity)
        {
            if (!isManagingPosition || account == null || instrument == null || positionQuantity <= 0)
                return;

            // 建仓单仍在成交中：bracket 是按「下单数量」建的，而持仓量还在变；
            // 若此时按已成交量收敛，会先减后加（改单抖动），中间一瞬保护量偏小。最多等 3 秒。
            if (pendingEntryOrder != null && IsActiveOrPendingState(pendingEntryOrder.OrderState) &&
                (DateTime.Now - pendingEntryOrderUtc).TotalSeconds < 3)
                return;

            // v13.11：TP1 成立时它的手数已从主 TP 里分出去（建仓 6 手 → TP 3 + TP1 3）。
            // 主 TP 只承担「TP1 没吃掉的那部分」：期望剩余 = 持仓 − 活动 TP1 的剩余手数。
            // 若仍按「TP = 持仓」同步，建仓后第一拍就会把主 TP 从 3 改回 6，等于撤销拆分。
            int tp1Remaining = GetActiveTp1RemainingQuantity();

            // v13.12：退出腿刚成交的窗口内，持仓快照可能还没扣掉这次成交量，
            // 此时不能用「持仓 − TP1 剩余」去调大主 TP（见下方 target 分支）。
            bool exitFillSettling = lastExitFillUtc != DateTime.MinValue &&
                (DateTime.Now - lastExitFillUtc).TotalMilliseconds < ExitFillQuantitySyncQuietMs;

            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOurOrder(order) || !IsCorrectExitOrderForSide(order, side))
                    continue;

                TrackCurrentBracketOrderReference(order);

                if (!IsChangeableState(order.OrderState))
                    continue;

                int desiredRemaining = positionQuantity;
                if (order.Name == targetOrderName)
                {
                    // TP1 被拒 / 被撤 / 全部成交后 tp1Remaining 归零，主 TP 自动补回全部持仓。
                    desiredRemaining = positionQuantity - tp1Remaining;
                    if (desiredRemaining <= 0)
                        desiredRemaining = 1;   // 极端：持仓已小于 TP1 剩余手数，主 TP 至少留 1 手

                    // v13.12：退出腿刚成交时，Filled 事件可能先于 Account.Positions 更新（同毫秒）。
                    // 若此刻快照仍是成交前的 6 手、TP1 剩余已归零，公式会算出 6 把主 TP 从 3 改回 6。
                    // 所以静默窗内只禁止「调大主 TP」，调小照常；等快照落地后自然相等、不改单。
                    int currentRemaining = order.Quantity - order.Filled;
                    if (exitFillSettling && desiredRemaining > currentRemaining)
                        continue;
                }

                int desiredTotalQuantity = order.Filled + desiredRemaining;
                if (desiredTotalQuantity <= 0 || desiredTotalQuantity > 1000)
                    continue;

                if (order.Quantity == desiredTotalQuantity)
                {
                    quantitySyncStates.Remove(QuantitySyncKey(order));
                    lastQuantityMismatchKey = string.Empty;
                    continue;
                }

                double livePrice = order.Name == stopOrderName ? order.StopPrice : order.LimitPrice;
                if (!IsValidPrice(livePrice))
                {
                    Log(string.Format("[手数同步跳过] {0} 当前价格无效({1})，不提交改单以免影响保护价格。", order.Name, livePrice));
                    continue;
                }

                if (!ShouldAttemptQuantitySync(order, desiredTotalQuantity))
                    continue;

                if (!AllowOrderOperation())
                {
                    Log("[手数同步跳过] 自动订单操作频率过高，本次未提交改单；保护单数量保持原状。");
                    continue;
                }

                // 冻结两条保护腿"当前已确认的工作价"作为守护目标：
                // 改单前后价格必须一致，这就是"数量变化不覆盖价格"。
                SnapshotExpectedPricesForGuard(side, order);

                try
                {
                    // 只改数量，同时显式写回当前已确认价格：
                    // 即使 NT8 内部用旧字段重建订单，也只会得到同一个价格。
                    order.QuantityChanged = desiredTotalQuantity;
                    if (order.Name == stopOrderName)
                        order.StopPriceChanged = RoundToTick(livePrice);
                    else
                        order.LimitPriceChanged = RoundToTick(livePrice);

                    account.Change(new Order[] { order });

                    Log(string.Format("[纯数量改单已提交] {0} | Qty {1}->{2} | Filled={3} | 显式保留价格={4}",
                        order.Name, order.Quantity, desiredTotalQuantity, order.Filled, livePrice));
                }
                catch (Exception ex)
                {
                    Log(string.Format("[数量改单失败] {0} | 目标数量={1} | {2}", order.Name, desiredTotalQuantity, ex.Message));
                }
            }
        }

        // TP1 数量只向下收敛：TP1 绝不允许大于当前持仓，否则成交时会把手数打到反向。
        // 这条与常规 SL/TP 的数量同步相互独立，互不影响。
        private void SynchronizeTp1Quantity(MarketPosition side, int positionQuantity)
        {
            if (!isManagingPosition || account == null || instrument == null || positionQuantity <= 0)
                return;

            // 同上：建仓单未成交完毕时不要收缩 TP1，否则会先缩到当前持仓、后面又回不来。
            if (pendingEntryOrder != null && IsActiveOrPendingState(pendingEntryOrder.OrderState) &&
                (DateTime.Now - pendingEntryOrderUtc).TotalSeconds < 3)
                return;

            Order tp1 = null;
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (order.Name != tp1OrderName || !IsActiveOrPendingState(order.OrderState))
                    continue;
                tp1 = order;
                break;
            }

            if (tp1 == null)
                return;

            activeTp1Order = tp1;

            if (!IsChangeableState(tp1.OrderState) || !IsCorrectExitActionForSide(tp1, side))
                return;

            int desiredTotalQuantity = tp1.Filled + positionQuantity;
            if (tp1.Quantity <= desiredTotalQuantity)
                return;

            if (!AllowOrderOperation())
            {
                Log("[TP1 收敛跳过] 自动订单操作频率过高，本次未改单；TP1 数量仍大于持仓，请人工核对。");
                return;
            }

            try
            {
                tp1.QuantityChanged = desiredTotalQuantity;
                tp1.LimitPriceChanged = RoundToTick(tp1.LimitPrice);
                account.Change(new Order[] { tp1 });
                Log(string.Format("[TP1 数量收敛] 持仓={0}，TP1 数量 {1} -> {2}（TP1 不得超过持仓）。",
                    positionQuantity, tp1.Quantity, desiredTotalQuantity));
            }
            catch (Exception ex)
            {
                Log("[TP1 数量收敛失败] " + ex.Message);
            }
        }

        // TP1 成交后自动保本：这里只排队，真正的改单由看门狗在延迟后执行。
        // 原因：TP1 的 Filled 回调比 Account.Positions 更新早，立即改单会读到旧数量。
        private void ArmAutoBreakevenAfterTp1()
        {
            if (autoBeDoneForCycle || autoBePendingUtc != DateTime.MinValue)
                return;

            autoBePendingUtc = DateTime.Now;
            watchdog.Start();
            Log(string.Format("[TP1 自动保本] 检测到 TP1 成交，{0} 毫秒后把止损推到保本（等待持仓数量落地）。",
                AutoBreakevenDelayMs));
        }

        private void ExecuteAutoBreakevenAfterTp1()
        {
            autoBeDoneForCycle = true;

            // allowLoosen = false：自动保本只在"能收紧"时动手，绝不把已经更有利的止损拉回保本。
            // 手动点 Move to BE 走的是 allowLoosen = true（遵循按钮的字面意思）。
            string message;
            if (MoveStopToBreakeven(false, out message))
            {
                Log("[TP1 自动保本] 已执行：" + message);
                return;
            }

            // 未执行分两种：仓位已平/已不归本实例管理（正常，TP1 一次吃掉整仓时会走这里）；
            // 其余原因（无有效行情、止损正在过渡、限流）需要人工留意。
            Log("[TP1 自动保本] 未执行：" + message);
        }

        // TP1 是独立订单，不会被 OCO 连带撤销。
        // v13.11：主 TP 的手数已改为「持仓 − TP1 数量」，所以主 TP 全部成交后剩下的仓位正好等于
        // TP1 的手数、由 TP1 接手平掉 —— 因此「TP 成交」不再撤 TP1（否则剩下那一半就没有止盈了）。
        // 止损数量恒等于持仓，只有止损腿 Filled 才会吃干净整个仓位，此时才要立刻撤掉 TP1，
        // 否则它会在账户已空的情况下继续挂着，一旦被触发就是反向开仓。
        private void CancelTp1AfterPositionClosed(Order filledLeg)
        {
            if (filledLeg == null || filledLeg.Filled <= 0)
                return;
            if (filledLeg.Name != stopOrderName || filledLeg.OrderState != OrderState.Filled)
                return;

            Order tp1 = null;
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (order.Name != tp1OrderName || !IsCancelableState(order.OrderState))
                    continue;
                tp1 = order;
                break;
            }
            if (tp1 == null)
                return;

            try
            {
                account.Cancel(new Order[] { tp1 });
                Log("[TP1 撤单] 止损腿成交已清空仓位，立即撤销 TP1（独立订单，OCO 不会连带撤它）。");
            }
            catch (Exception ex)
            {
                Log("[TP1 撤单失败] " + ex.Message);
            }
        }

        private void SnapshotExpectedPricesForGuard(MarketPosition side, Order changedOrder)
        {
            // 两条腿的"期望价"一律优先取实盘工作价。
            // 绝不能拿可能落后的记忆价去当期望值，否则守护会把你刚手动改的价"纠正"回旧价。
            Order stopLeg = changedOrder.Name == stopOrderName ? changedOrder : FindOurLeg(stopOrderName, side);
            Order targetLeg = changedOrder.Name == targetOrderName ? changedOrder : FindOurLeg(targetOrderName, side);

            expectedStopPrice = 0;
            expectedTargetPrice = 0;

            if (stopLeg != null && IsValidPrice(stopLeg.StopPrice))
                expectedStopPrice = RoundToTick(stopLeg.StopPrice);
            if (targetLeg != null && IsValidPrice(targetLeg.LimitPrice))
                expectedTargetPrice = RoundToTick(targetLeg.LimitPrice);

            // 仅当该腿不存在时才退回记忆价。
            if (!IsValidPrice(expectedStopPrice) && IsValidPrice(managedStopPrice))
                expectedStopPrice = managedStopPrice;
            if (!IsValidPrice(expectedTargetPrice) && IsValidPrice(managedTargetPrice))
                expectedTargetPrice = managedTargetPrice;

            // 顺手用实盘价刷新记忆价。
            if (stopLeg != null && IsValidPrice(expectedStopPrice))
                managedStopPrice = expectedStopPrice;
            if (targetLeg != null && IsValidPrice(expectedTargetPrice))
                managedTargetPrice = expectedTargetPrice;

            if (IsValidPrice(expectedStopPrice) || IsValidPrice(expectedTargetPrice))
                ArmPriceGuard();
        }

        private Order FindOurLeg(string name, MarketPosition side)
        {
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOurOrder(order) || order.Name != name)
                    continue;
                if (!IsActiveOrPendingState(order.OrderState))
                    continue;
                if (!IsCorrectExitOrderForSide(order, side))
                    continue;
                return order;
            }
            return null;
        }

        private string QuantitySyncKey(Order order)
        {
            if (order == null)
                return string.Empty;
            return string.IsNullOrEmpty(order.OrderId)
                ? order.Name + "|" + order.Quantity
                : order.OrderId;
        }

        private bool ShouldAttemptQuantitySync(Order order, int desiredQuantity)
        {
            string key = QuantitySyncKey(order);
            QuantitySyncState state;
            if (!quantitySyncStates.TryGetValue(key, out state))
            {
                state = new QuantitySyncState();
                quantitySyncStates[key] = state;
            }

            if (state.TargetQuantity != desiredQuantity)
            {
                state.TargetQuantity = desiredQuantity;
                state.Attempts = 0;
            }

            if (state.Attempts >= MaxQuantitySyncAttemptsPerTarget)
            {
                if (!string.Equals(lastQuantityMismatchKey, key + "|" + desiredQuantity, StringComparison.Ordinal))
                {
                    lastQuantityMismatchKey = key + "|" + desiredQuantity;
                    Log(string.Format("[手数同步放弃] {0} 已尝试 {1} 次仍未同步到 {2}。为避免反复改单，本目标数量不再重试；请在 Orders 标签手动处理。",
                        order.Name, state.Attempts, desiredQuantity));
                }
                return false;
            }

            // v13.13：往下调（desiredQuantity < 当前挂单数量）是降低风险的收缩，不等 1.5 秒重试间隔、立即提交。
            // 事故：TP1 部分成交后 SL 6→5 刚提交，TP1 剩余成交（仓位 5→3）后 SL 需 5→3，
            // 被 1.5 秒间隔挡在 34.198 / 34.953 两次同步之外，此后无新事件 → SL 停在 5 手 → 触发后反手 Long 2。
            bool isShrink = desiredQuantity < order.Quantity;
            if (!isShrink && state.LastAttemptUtc != DateTime.MinValue &&
                (DateTime.UtcNow - state.LastAttemptUtc).TotalMilliseconds < QuantitySyncRetryDelayMs)
                return false;

            state.Attempts++;
            state.LastAttemptUtc = DateTime.UtcNow;
            return true;
        }

        // ------------------------------------------------------------------
        // 保护腿覆盖：只用已确认价格补腿，绝不按均价重算
        // ------------------------------------------------------------------
        private void EnsureManagedBracketCoverage(MarketPosition side, int positionQuantity, string reason)
        {
            if (!isManagingPosition || flatAllBusy || account == null || instrument == null ||
                side == MarketPosition.Flat || positionQuantity <= 0)
                return;

            if (lastBracketRepairAttempt != DateTime.MinValue &&
                (DateTime.Now - lastBracketRepairAttempt).TotalMilliseconds < BracketRepairDelayMs)
                return;

            Order liveStop = null;
            Order liveTarget = null;
            bool stopInTransition = false;
            bool targetInTransition = false;

            bool otherStopExists = false;
            bool otherTargetExists = false;
            double otherStopPrice = 0;
            double otherTargetPrice = 0;

            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (order.Instrument == null || order.Instrument.FullName != instrument.FullName)
                    continue;

                if (!IsOurOrder(order) && IsActiveOrPendingState(order.OrderState) &&
                    IsCorrectExitActionForSide(order, side))
                {
                    if (order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit)
                    {
                        otherStopExists = true;
                        if (IsValidPrice(order.StopPrice))
                            otherStopPrice = order.StopPrice;
                    }
                    else if (order.OrderType == OrderType.Limit)
                    {
                        otherTargetExists = true;
                        if (IsValidPrice(order.LimitPrice))
                            otherTargetPrice = order.LimitPrice;
                    }
                    continue;
                }

                if (!IsOurOrder(order) || !IsCorrectExitOrderForSide(order, side))
                    continue;

                if (order.Name == stopOrderName)
                {
                    if (IsActiveOrPendingState(order.OrderState))
                    {
                        if (liveStop == null)
                            liveStop = order;
                        if (IsChangeableState(order.OrderState))
                        {
                            stopInTransition = false;
                            if (!RunPriceGuard(order))
                                CaptureConfirmedManagedPrice(order);
                        }
                        else
                        {
                            stopInTransition = true;
                        }
                    }
                }
                else if (order.Name == targetOrderName)
                {
                    if (IsActiveOrPendingState(order.OrderState))
                    {
                        if (liveTarget == null)
                            liveTarget = order;
                        if (IsChangeableState(order.OrderState))
                        {
                            targetInTransition = false;
                            if (!RunPriceGuard(order))
                                CaptureConfirmedManagedPrice(order);
                        }
                        else
                        {
                            targetInTransition = true;
                        }
                    }
                }
            }

            if (liveStop == null && activeStopOrder != null && IsOurOrder(activeStopOrder) &&
                IsActiveOrPendingState(activeStopOrder.OrderState))
            {
                liveStop = activeStopOrder;
                CaptureConfirmedManagedPrice(liveStop);
                stopInTransition = !IsChangeableState(liveStop.OrderState);
            }
            if (liveTarget == null && activeTargetOrder != null && IsOurOrder(activeTargetOrder) &&
                IsActiveOrPendingState(activeTargetOrder.OrderState))
            {
                liveTarget = activeTargetOrder;
                CaptureConfirmedManagedPrice(liveTarget);
                targetInTransition = !IsChangeableState(liveTarget.OrderState);
            }

            // 以实盘工作价作为价格来源。
            if (liveStop != null && IsValidPrice(liveStop.StopPrice))
                managedStopPrice = RoundToTick(liveStop.StopPrice);
            if (liveTarget != null && IsValidPrice(liveTarget.LimitPrice))
                managedTargetPrice = RoundToTick(liveTarget.LimitPrice);

            if (liveStop == null && otherStopExists && IsValidPrice(otherStopPrice))
                managedStopPrice = RoundToTick(otherStopPrice);
            if (liveTarget == null && otherTargetExists && IsValidPrice(otherTargetPrice))
                managedTargetPrice = RoundToTick(otherTargetPrice);

            bool needStop = liveStop == null && !stopInTransition && !stopLegRepairBlocked && !otherStopExists;
            bool needTarget = liveTarget == null && !targetInTransition && !targetLegRepairBlocked && !otherTargetExists;

            // v13.11：主 TP 数量拆分后，主 TP 全部成交（不再活动）属于正常状态 —— 剩余仓位由 TP1 接手。
            // TP1 仍在活动且其剩余手数覆盖当前持仓时，不算「止盈腿缺失」。
            if (needTarget && GetActiveTp1RemainingQuantity() >= positionQuantity)
                needTarget = false;

            // 自动补腿已禁用（v13.7）：建仓时创建的两条腿是唯一来源，此后缺腿只提示，不创建、不提交任何订单。
            // 这一条同时保证"平仓腿成交瞬间"不会再有我们的新单与 NT8 的 OCO 联动撤单并发。
            if (!AutoRepairMissingLegsEnabled)
            {
                DateTime now = DateTime.Now;
                // 两段静默：① 退出腿刚成交（腿已进入终态，不是"缺失"）；② 刚提交建仓 bracket（单还没进活动列表）。
                bool quietWindow =
                    (lastExitFillUtc != DateTime.MinValue && (now - lastExitFillUtc).TotalMilliseconds < ExitFillQuietMs) ||
                    (lastBracketSubmitUtc != DateTime.MinValue && (now - lastBracketSubmitUtc).TotalMilliseconds < ExitFillQuietMs);

                if (needStop && !missingStopLoggedForCycle && !quietWindow)
                {
                    missingStopLoggedForCycle = true;
                    Log(string.Format("[保护腿缺失] 止损腿不在活动订单中（原因={0} | 持仓数量={1}）。"
                        + "自动补腿已禁用，不会自动重建；如仍需止损，请在 Orders 标签人工处理。",
                        reason, positionQuantity));
                }
                if (needTarget && !missingTargetLoggedForCycle && !quietWindow)
                {
                    missingTargetLoggedForCycle = true;
                    Log(string.Format("[保护腿缺失] 止盈腿不在活动订单中（原因={0} | 持仓数量={1}）。"
                        + "自动补腿已禁用，不会自动重建；如仍需止盈，请在 Orders 标签人工处理。",
                        reason, positionQuantity));
                }

                needStop = false;
                needTarget = false;
            }

            if (liveStop == null && otherStopExists && !otherStopHandledLogged)
            {
                otherStopHandledLogged = true;
                Log("[保护单已存在] 同方向已有非本实例的活动止损单（价格=" + otherStopPrice +
                    "）。为避免重复保护导致反向平仓，本次不补止损，并已把该价格登记为当前止损价。");
            }
            if (liveTarget == null && otherTargetExists && !otherTargetHandledLogged)
            {
                otherTargetHandledLogged = true;
                Log("[保护单已存在] 同方向已有非本实例的活动止盈单（价格=" + otherTargetPrice +
                    "）。为避免重复保护，本次不补止盈，并已把该价格登记为当前止盈价。");
            }

            if (!needStop && !needTarget)
                return;

            if (!IsValidPrice(managedStopPrice) || !IsValidPrice(managedTargetPrice))
            {
                Log("[补腿暂停] 没有可用的已确认止损/止盈价格。为避免按均价恢复成初始价格，本次不补腿；请检查 Orders 标签并手动处理。");
                return;
            }

            if (!AllowOrderOperation())
            {
                Log("[补腿暂停] 自动订单操作频率过高，本次未提交补腿订单。");
                return;
            }

            if (needStop && needTarget)
            {
                activeOcoId = "PMOCO_" + instanceToken + "_R_" + Guid.NewGuid().ToString("N");
                ownedOcoIds.Add(activeOcoId);
                activeStopOrder = null;
                activeTargetOrder = null;
            }
            else if (string.IsNullOrEmpty(activeOcoId))
            {
                activeOcoId = "PMOCO_" + instanceToken + "_R_" + Guid.NewGuid().ToString("N");
                ownedOcoIds.Add(activeOcoId);
            }

            OrderAction exitAction = side == MarketPosition.Long ? OrderAction.Sell : OrderAction.BuyToCover;
            string repairOco = activeOcoId;
            List<Order> repairs = new List<Order>();
            try
            {
                if (needStop)
                {
                    Order stop = account.CreateOrder(instrument, exitAction, OrderType.StopMarket, OrderEntry.Automated,
                        TimeInForce.Day, positionQuantity, 0, managedStopPrice, repairOco, stopOrderName, Core.Globals.MaxDate, null);
                    if (stop == null)
                        throw new InvalidOperationException("无法创建缺失的止损单。");
                    activeStopOrder = stop;
                    repairs.Add(stop);
                }

                if (needTarget)
                {
                    Order target = account.CreateOrder(instrument, exitAction, OrderType.Limit, OrderEntry.Automated,
                        TimeInForce.Day, positionQuantity, managedTargetPrice, 0, repairOco, targetOrderName, Core.Globals.MaxDate, null);
                    if (target == null)
                        throw new InvalidOperationException("无法创建缺失的止盈单。");
                    activeTargetOrder = target;
                    repairs.Add(target);
                }

                if (repairs.Count > 0)
                {
                    lastBracketRepairAttempt = DateTime.Now;
                    account.Submit(repairs.ToArray());
                    Log(string.Format("[保护单补腿] 原因={0} | {1} x {2} | SL={3} | TP={4} | 只补缺失的腿，价格沿用最后确认值，不按均价重算。",
                        reason, side, positionQuantity, managedStopPrice, managedTargetPrice));
                }
            }
            catch (Exception ex)
            {
                lastBracketRepairAttempt = DateTime.Now;
                Log("[保护单补腿失败] " + ex.Message + "。请检查账户实际持仓和 Orders 标签。");
            }
        }

        private void CancelAllOwnedBracketOrders()
        {
            if (account == null)
                return;

            List<Order> cancel = new List<Order>();
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOurOrder(order) || IsTerminalState(order.OrderState) ||
                    order.OrderState == OrderState.CancelPending || order.OrderState == OrderState.CancelSubmitted)
                    continue;
                if (IsCancelableState(order.OrderState))
                    cancel.Add(order);
            }

            if (cancel.Count == 0)
                return;

            try
            {
                account.Cancel(cancel.ToArray());
                Log("[自动保护单撤单请求] 已请求撤销本 AddOn 的 " + cancel.Count + " 张订单。");
            }
            catch (Exception ex)
            {
                TryLogSafe("[自动保护单撤单失败] " + ex.Message);
            }
        }

        private bool HasActiveOurExitLegs()
        {
            foreach (Order order in GetAccountOrdersSnapshot())
                if (IsOurOrder(order) && IsActiveOrPendingState(order.OrderState))
                    return true;
            return false;
        }

        private List<Order> GetAccountOrdersSnapshot()
        {
            List<Order> result = new List<Order>();
            if (account == null)
                return result;

            try
            {
                lock (account.Orders)
                {
                    foreach (Order order in account.Orders)
                        result.Add(order);
                }
            }
            catch (Exception ex)
            {
                TryLogSafe("[读取订单列表异常] " + ex.Message);
            }
            return result;
        }

        // 所有权：订单名（含实例 token）为主，已登记的 OCO 为辅。
        private bool IsOurOrder(Order order)
        {
            if (order == null || order.Instrument == null || instrument == null)
                return false;
            if (order.Instrument.FullName != instrument.FullName)
                return false;
            if (order.Name == stopOrderName || order.Name == targetOrderName || order.Name == tp1OrderName)
                return true;
            return !string.IsNullOrEmpty(order.Oco) && ownedOcoIds.Contains(order.Oco);
        }

        private bool IsCorrectExitOrderForSide(Order order, MarketPosition side)
        {
            if (!IsCorrectExitActionForSide(order, side))
                return false;
            if (order.Name == stopOrderName)
                return order.OrderType == OrderType.StopMarket || order.OrderType == OrderType.StopLimit;
            if (order.Name == targetOrderName)
                return order.OrderType == OrderType.Limit || order.OrderType == OrderType.StopLimit;
            return false;
        }

        // 只认真正的平仓动作：多头用 Sell，空头用 BuyToCover。
        // SellShort / Buy 属于反向开仓，不能当成已有保护单。
        private static bool IsCorrectExitActionForSide(Order order, MarketPosition side)
        {
            if (order == null)
                return false;
            if (side == MarketPosition.Long)
                return order.OrderAction == OrderAction.Sell;
            if (side == MarketPosition.Short)
                return order.OrderAction == OrderAction.BuyToCover;
            return false;
        }

        private static bool IsValidPrice(double price)
        {
            return price > 0 && !double.IsNaN(price) && !double.IsInfinity(price);
        }

        private double PriceTolerance()
        {
            double tick = (instrument != null && instrument.MasterInstrument != null)
                ? instrument.MasterInstrument.TickSize
                : 0.0001;
            return Math.Max(tick * 0.5, 1e-9);
        }

        private double RoundToTick(double price)
        {
            if (instrument == null || instrument.MasterInstrument == null)
                return price;
            return instrument.MasterInstrument.RoundToTickSize(price);
        }

        private static bool IsChangeableState(OrderState state)
        {
            return state == OrderState.Working || state == OrderState.Accepted || state == OrderState.PartFilled;
        }

        private static bool IsCancelableState(OrderState state)
        {
            return state == OrderState.Initialized || state == OrderState.Submitted ||
                   state == OrderState.Accepted || state == OrderState.Working ||
                   state == OrderState.Suspended || state == OrderState.TriggerPending ||
                   state == OrderState.PartFilled || state == OrderState.ChangePending ||
                   state == OrderState.ChangeSubmitted || state == OrderState.Unknown;
        }

        private static bool IsActiveOrPendingState(OrderState state)
        {
            return IsCancelableState(state) || state == OrderState.CancelPending || state == OrderState.CancelSubmitted;
        }

        private static bool IsTerminalState(OrderState state)
        {
            return state == OrderState.Cancelled || state == OrderState.Filled || state == OrderState.Rejected;
        }

        private string GetBracketSummary()
        {
            if (!configured)
                return "No account / instrument selected";
            if (!isManagingPosition)
                return latestQuantity > 0 ? "Position is not managed (existing position at monitor start or not owned by this AddOn)." : "No managed bracket";

            List<BracketLegSnapshot> legs = GetBracketLegs();
            if (legs.Count == 0)
                return "No active SL/TP right now. Check the Orders tab.";

            List<string> parts = new List<string>();
            foreach (BracketLegSnapshot leg in legs)
                parts.Add(string.IsNullOrEmpty(leg.PnlText) ? leg.Text : leg.Text + " | " + leg.PnlText);
            return string.Join("\n", parts.ToArray());
        }

        // 当前仍然有效（Active/Pending）的 SL / TP / TP1 腿；固定按 SL、TP、TP1 顺序。
        // 已 Cancelled / Filled / Rejected 的历史订单不再显示，避免把多轮持仓的旧单混在一起。
        private List<BracketLegSnapshot> GetBracketLegs()
        {
            List<BracketLegSnapshot> legs = new List<BracketLegSnapshot>();
            if (!configured || !isManagingPosition)
                return legs;

            Order stop = null;
            Order target = null;
            Order tp1 = null;
            foreach (Order order in GetAccountOrdersSnapshot())
            {
                if (!IsOurOrder(order) || !IsActiveOrPendingState(order.OrderState))
                    continue;

                if (order.Name == stopOrderName && stop == null)
                    stop = order;
                else if (order.Name == targetOrderName && target == null)
                    target = order;
                else if (order.Name == tp1OrderName && tp1 == null)
                    tp1 = order;
            }

            if (stop != null)
                legs.Add(BuildBracketLeg("SL", stop.OrderState, stop.Quantity, stop.Filled, stop.StopPrice));
            if (target != null)
                legs.Add(BuildBracketLeg("TP", target.OrderState, target.Quantity, target.Filled, target.LimitPrice));
            if (tp1 != null)
                legs.Add(BuildBracketLeg("TP1", tp1.OrderState, tp1.Quantity, tp1.Filled, tp1.LimitPrice));
            return legs;
        }

        // 单条腿的展示：价格 + 按当前持仓均价算出的"该腿全部成交时的预计盈亏"。
        // 亏损/盈利的颜色由 PnlTone 决定（-1 红 / +1 绿 / 0 默认色）；无有效价或持仓为空时 "--"。
        private BracketLegSnapshot BuildBracketLeg(string label, OrderState state, int quantity, int filled, double exitPrice)
        {
            BracketLegSnapshot leg = new BracketLegSnapshot();
            leg.Name = string.Format("{0} {1}", label, state);
            leg.QtyText = string.Format("Qty {0}", quantity);
            leg.PriceText = exitPrice.ToString(CultureInfo.InvariantCulture);
            leg.Text = string.Format("{0} | {1} | {2}", leg.Name, leg.QtyText, leg.PriceText);
            leg.PnlText = "--";
            leg.PnlTone = 0;

            int remaining = quantity - filled;
            if (remaining <= 0)
                remaining = quantity;

            double pnl;
            if (IsValidPrice(exitPrice) &&
                TryComputeExitPnl(latestSide, remaining, latestAveragePrice, exitPrice, out pnl))
            {
                int tone;
                leg.PnlText = FormatPnlMoney(pnl, out tone);
                leg.PnlTone = tone;
            }
            return leg;
        }

        // 每手每 tick 的货币价值（MNQ/NQ：PointValue × TickSize）。
        private double GetTickValue()
        {
            if (instrument == null || instrument.MasterInstrument == null)
                return 0;
            double tickSize = instrument.MasterInstrument.TickSize;
            double tickValue = instrument.MasterInstrument.PointValue * tickSize;
            if (double.IsNaN(tickValue) || double.IsInfinity(tickValue) || tickValue <= 0)
                return 0;
            return tickValue;
        }

        // 以当前持仓方向/均价估算"指定数量在 exitPrice 成交"的盈亏（货币；Long: 价高为盈，Short 反之）。
        private bool TryComputeExitPnl(MarketPosition side, int quantity, double averagePrice, double exitPrice, out double pnl)
        {
            pnl = 0;
            if (side == MarketPosition.Flat || quantity <= 0)
                return false;
            if (!IsValidPrice(averagePrice) || !IsValidPrice(exitPrice))
                return false;
            if (instrument == null || instrument.MasterInstrument == null)
                return false;

            double tickSize = instrument.MasterInstrument.TickSize;
            double tickValue = GetTickValue();
            if (tickSize <= 0 || tickValue <= 0)
                return false;

            double ticks = (exitPrice - averagePrice) / tickSize;
            if (side == MarketPosition.Short)
                ticks = -ticks;
            pnl = ticks * tickValue * quantity;
            return true;
        }

        // 立刻平仓价：多头按 Bid（卖出）、空头按 Ask（买入）；行情未就绪返回 false。
        private bool TryGetMarkPrice(MarketPosition side, out double price)
        {
            price = side == MarketPosition.Short ? lastAsk : lastBid;
            return IsValidPrice(price);
        }

        // 金额格式：$100 / -$37.5 / $0；正数不加 + 号，最多两位小数并去尾零。
        // tone：-1 亏损（红）/ +1 盈利（绿）/ 0 中性。
        private static string FormatPnlMoney(double value, out int tone)
        {
            double rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
            tone = rounded > 0.004 ? 1 : (rounded < -0.004 ? -1 : 0);
            if (tone == 0)
                return "$0";

            string abs = Math.Abs(rounded).ToString("0.##", CultureInfo.InvariantCulture);
            return tone < 0 ? "-$" + abs : "$" + abs;
        }

        private void ReadPosition(Account sourceAccount, Instrument sourceInstrument,
            out MarketPosition side, out int quantity, out double averagePrice)
        {
            side = MarketPosition.Flat;
            quantity = 0;
            averagePrice = 0;
            if (sourceAccount == null || sourceInstrument == null)
                return;

            try
            {
                lock (sourceAccount.Positions)
                {
                    foreach (Position position in sourceAccount.Positions)
                    {
                        if (position.Instrument == null || position.Instrument.FullName != sourceInstrument.FullName)
                            continue;
                        side = position.MarketPosition;
                        quantity = side == MarketPosition.Flat ? 0 : Math.Abs(position.Quantity);
                        averagePrice = position.AveragePrice;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                TryLogSafe("[读取持仓异常] " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 风险参数持久化（Stop Loss $ / Take Profit $ / BE offset ticks）
        // ------------------------------------------------------------------
        public void GetRiskSettings(out double stopAmount, out double targetAmount, out int beOffsetTicks)
        {
            stopAmount = stopLossRiskAmount;
            targetAmount = takeProfitTargetAmount;
            beOffsetTicks = breakevenOffsetTicks;
        }

        // 面板在用户提交输入时调用：立即更新内存值并落盘。
        // 即使此时还没选好账户/合约（Configure 未执行），参数也不会丢。
        public void SaveRiskSettings(double stopAmount, double targetAmount, int beOffsetTicks)
        {
            try
            {
                if (!IsValidRiskSettings(stopAmount, targetAmount, beOffsetTicks))
                    return;

                bool changed = Math.Abs(stopLossRiskAmount - stopAmount) > 1e-9 ||
                               Math.Abs(takeProfitTargetAmount - targetAmount) > 1e-9 ||
                               breakevenOffsetTicks != beOffsetTicks;

                stopLossRiskAmount = stopAmount;
                takeProfitTargetAmount = targetAmount;
                breakevenOffsetTicks = beOffsetTicks;

                SaveSettings();
                if (changed)
                    PublishSnapshot();
            }
            catch (Exception ex)
            {
                TryLogSafe("[设置保存失败] " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 面板窗口位置持久化（AddOn 窗口不会进入 NT8 的 workspace 存档）
        // ------------------------------------------------------------------
        // 返回 false 表示从未记录过位置（首次运行或文件被删），窗口用默认尺寸居中。
        public bool GetWindowPlacement(out double left, out double top, out double width, out double height,
            out bool maximized, out bool wasOpen)
        {
            left = windowLeft;
            top = windowTop;
            width = windowWidth;
            height = windowHeight;
            maximized = windowMaximized;
            wasOpen = windowWasOpen;
            return !double.IsNaN(windowLeft) && !double.IsNaN(windowTop) &&
                   !double.IsInfinity(windowLeft) && !double.IsInfinity(windowTop);
        }

        public void SaveWindowPlacement(double left, double top, double width, double height,
            bool maximized, bool wasOpen)
        {
            try
            {
                if (double.IsNaN(left) || double.IsNaN(top) || double.IsInfinity(left) || double.IsInfinity(top))
                    return;
                if (double.IsNaN(width) || double.IsNaN(height) || width < 200 || height < 200)
                    return;

                bool changed = !AreClose(windowLeft, left) || !AreClose(windowTop, top) ||
                               !AreClose(windowWidth, width) || !AreClose(windowHeight, height) ||
                               windowMaximized != maximized || windowWasOpen != wasOpen;

                windowLeft = left;
                windowTop = top;
                windowWidth = width;
                windowHeight = height;
                windowMaximized = maximized;
                windowWasOpen = wasOpen;

                if (changed)
                    SaveSettings();
            }
            catch (Exception ex)
            {
                TryLogSafe("[窗口位置保存失败] " + ex.Message);
            }
        }

        private static bool AreClose(double a, double b)
        {
            return Math.Abs(a - b) < 0.5;
        }

        private static bool IsValidRiskSettings(double stopAmount, double targetAmount, int beOffsetTicks)
        {
            return stopAmount > 0 && stopAmount <= 100000 &&
                   targetAmount > 0 && targetAmount <= 100000 &&
                   beOffsetTicks >= 0 && beOffsetTicks <= 50;
        }

        private void LoadSettings()
        {
            try
            {
                string path = ResolveSettingsPath();
                if (!File.Exists(path))
                {
                    lastSavedSettingsSignature = SettingsSignature();
                    return;
                }

                double stop = stopLossRiskAmount;
                double target = takeProfitTargetAmount;
                int be = breakevenOffsetTicks;

                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = (raw ?? string.Empty).Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    int separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    string key = line.Substring(0, separator).Trim();
                    string valueText = line.Substring(separator + 1).Trim();

                    // 布尔键先处理：后面统一按数字解析，布尔值会在这里被拦下。
                    if (key == "WindowMaximized" || key == "WindowWasOpen")
                    {
                        bool flag;
                        if (!bool.TryParse(valueText, out flag))
                            continue;

                        if (key == "WindowMaximized")
                            windowMaximized = flag;
                        else
                            windowWasOpen = flag;
                        continue;
                    }

                    double parsed;
                    if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        continue;

                    if (key == "StopLossRiskAmount")
                        stop = parsed;
                    else if (key == "TakeProfitTargetAmount")
                        target = parsed;
                    else if (key == "BreakevenOffsetTicks")
                        be = (int)Math.Round(parsed);
                    else if (key == "WindowLeft")
                        windowLeft = parsed;
                    else if (key == "WindowTop")
                        windowTop = parsed;
                    else if (key == "WindowWidth")
                        windowWidth = parsed;
                    else if (key == "WindowHeight")
                        windowHeight = parsed;
                }

                if (IsValidRiskSettings(stop, target, be))
                {
                    stopLossRiskAmount = stop;
                    takeProfitTargetAmount = target;
                    breakevenOffsetTicks = be;
                }

                if (windowWidth < 200 || windowHeight < 200)
                {
                    windowWidth = 470;
                    windowHeight = 800;
                }

                lastSavedSettingsSignature = SettingsSignature();
                TryLogSafe(string.Format("[设置已载入] Stop Loss=${0:F2} | Take Profit=${1:F2} | BE offset={2} ticks | 文件={3}",
                    stopLossRiskAmount, takeProfitTargetAmount, breakevenOffsetTicks, path));

                if (!double.IsNaN(windowLeft) && !double.IsNaN(windowTop))
                    TryLogSafe(string.Format("[窗口位置已载入] Left={0:F0} Top={1:F0} {2:F0}x{3:F0} | 最大化={4} | 上次开着={5}",
                        windowLeft, windowTop, windowWidth, windowHeight, windowMaximized, windowWasOpen));
            }
            catch (Exception ex)
            {
                TryLogSafe("[设置读取失败] " + ex.Message);
            }
        }

        private void SaveSettings()
        {
            try
            {
                string signature = SettingsSignature();
                if (string.Equals(signature, lastSavedSettingsSignature, StringComparison.Ordinal))
                    return;

                string path = ResolveSettingsPath();
                List<string> lines = new List<string>();
                lines.Add("# Position Manager AddOn " + PositionManagerAddOn.BuildTag + " settings (auto-generated).");
                lines.Add("StopLossRiskAmount=" + stopLossRiskAmount.ToString("0.##", CultureInfo.InvariantCulture));
                lines.Add("TakeProfitTargetAmount=" + takeProfitTargetAmount.ToString("0.##", CultureInfo.InvariantCulture));
                lines.Add("BreakevenOffsetTicks=" + breakevenOffsetTicks.ToString(CultureInfo.InvariantCulture));

                if (!double.IsNaN(windowLeft) && !double.IsNaN(windowTop))
                {
                    lines.Add("WindowLeft=" + windowLeft.ToString("0.###", CultureInfo.InvariantCulture));
                    lines.Add("WindowTop=" + windowTop.ToString("0.###", CultureInfo.InvariantCulture));
                }
                lines.Add("WindowWidth=" + windowWidth.ToString("0.###", CultureInfo.InvariantCulture));
                lines.Add("WindowHeight=" + windowHeight.ToString("0.###", CultureInfo.InvariantCulture));
                lines.Add("WindowMaximized=" + (windowMaximized ? "True" : "False"));
                lines.Add("WindowWasOpen=" + (windowWasOpen ? "True" : "False"));

                File.WriteAllLines(path, lines.ToArray());
                lastSavedSettingsSignature = signature;
            }
            catch (Exception ex)
            {
                TryLogSafe("[设置保存失败] " + ex.Message);
            }
        }

        private string SettingsSignature()
        {
            return stopLossRiskAmount.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   takeProfitTargetAmount.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   breakevenOffsetTicks.ToString(CultureInfo.InvariantCulture) + "|" +
                   windowLeft.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   windowTop.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   windowWidth.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   windowHeight.ToString("0.###", CultureInfo.InvariantCulture) + "|" +
                   (windowMaximized ? "1" : "0") + "|" +
                   (windowWasOpen ? "1" : "0");
        }

        private string ResolveSettingsPath()
        {
            if (!string.IsNullOrEmpty(settingsFilePath))
                return settingsFilePath;

            string directory = null;
            try
            {
                directory = Core.Globals.UserDataDir;
            }
            catch
            {
            }

            if (string.IsNullOrEmpty(directory))
            {
                string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                directory = Path.Combine(documents, "NinjaTrader 8");
            }

            settingsFilePath = Path.Combine(directory, "PositionManagerAddOn.settings.txt");
            return settingsFilePath;
        }

        private void PublishSnapshot()
        {
            try
            {
                Action<PositionManagerSnapshot> handler = SnapshotUpdated;
                if (handler != null)
                    handler(GetSnapshot());
            }
            catch (Exception ex)
            {
                TryLogSafe("[快照发布异常] " + ex.Message);
            }
        }

        private void ResetManagedCycleState()
        {
            isManagingPosition = false;
            managedSide = MarketPosition.Flat;
            activeOcoId = null;
            activeStopOrder = null;
            activeTargetOrder = null;
            activeTp1Order = null;
            managedStopPrice = 0;
            managedTargetPrice = 0;
            autoBePendingUtc = DateTime.MinValue;
            autoBeDoneForCycle = false;
            pendingEntryQuantity = 0;
            pendingEntryOrder = null;
            pendingEntryOrderUtc = DateTime.MinValue;
            expectedStopPrice = 0;
            expectedTargetPrice = 0;
            priceGuardUntilUtc = DateTime.MinValue;
            priceGuardCorrections = 0;
            pendingBracketCreation = false;
            pendingBracketSide = MarketPosition.Flat;
            pendingBracketQuantity = 0;
            pendingBracketAveragePrice = 0;
            bracketIssuedForCurrentPosition = false;
            stopLegRepairBlocked = false;
            targetLegRepairBlocked = false;
            otherStopHandledLogged = false;
            otherTargetHandledLogged = false;
            lastExitFillUtc = DateTime.MinValue;
            missingStopLoggedForCycle = false;
            missingTargetLoggedForCycle = false;
            pendingBracketWaitStartedUtc = DateTime.MinValue;
            pendingBracketWaitLogged = false;
            lastQuantityMismatchKey = string.Empty;
        }

        private void FinalizeManagedPositionFlat()
        {
            flatObservedSince = DateTime.MinValue;
            bool hadManaged = isManagingPosition || pendingBracketCreation || bracketIssuedForCurrentPosition;
            ResetManagedCycleState();
            lastObservedSide = MarketPosition.Flat;
            CancelAllOwnedBracketOrders();
            if (hadManaged)
                Log("[平仓确认] 账户连续保持空仓；已结束当前管理周期并请求撤销残余保护单。下一次新开仓才会重新计算初始价格。");
            PublishSnapshot();
        }

        private void TryCreatePendingBracket()
        {
            if (!pendingBracketCreation || flatAllBusy || !configured)
                return;

            MarketPosition side = pendingBracketSide;
            int quantity = pendingBracketQuantity;
            double averagePrice = pendingBracketAveragePrice;

            if (side == MarketPosition.Flat || quantity <= 0)
            {
                pendingBracketCreation = false;
                return;
            }

            if (isManagingPosition && managedSide == side)
            {
                pendingBracketCreation = false;
                SynchronizeOwnedBracketQuantity(side, quantity);
                SynchronizeTp1Quantity(side, quantity);
                EnsureManagedBracketCoverage(side, quantity, "pending-cycle reconciliation");
                return;
            }

            if (HasActiveOurExitLegs())
            {
                CancelAllOwnedBracketOrders();
                if (pendingBracketWaitStartedUtc == DateTime.MinValue)
                    pendingBracketWaitStartedUtc = DateTime.UtcNow;
                if (!pendingBracketWaitLogged && (DateTime.UtcNow - pendingBracketWaitStartedUtc).TotalSeconds >= 10)
                {
                    pendingBracketWaitLogged = true;
                    Log("[保护单等待] 上一轮残余保护单撤单尚未确认，暂不创建新 OCO；若长时间未完成请手动检查 Orders 标签。");
                }
                return;
            }

            pendingBracketCreation = false;
            pendingBracketSide = MarketPosition.Flat;
            pendingBracketQuantity = 0;
            pendingBracketAveragePrice = 0;
            pendingBracketWaitStartedUtc = DateTime.MinValue;
            pendingBracketWaitLogged = false;

            managedStopPrice = 0;
            managedTargetPrice = 0;
            activeStopOrder = null;
            activeTargetOrder = null;

            CreateInitialBracketOrders(side, averagePrice, quantity);
        }

        // 只有这里会按开仓均价计算保护价，而且一个持仓周期只会执行一次。
        private void CreateInitialBracketOrders(MarketPosition side, double averagePrice, int quantity)
        {
            if (account == null || instrument == null || side == MarketPosition.Flat || quantity <= 0)
                return;

            // 建仓数量以「下单数量」为准：市价单视为全部成交。
            // 分批成交时 Account.Positions 会先报较小的量（实测先报 2/3），若按它计算，
            // 止损距离会被稀释（$50 预算摊到更少的手数 → 距离更远）、TP1 也会少一手。
            int plannedQuantity = pendingEntryQuantity > quantity ? pendingEntryQuantity : quantity;
            pendingEntryQuantity = 0;

            if (plannedQuantity != quantity)
                Log(string.Format("[建仓数量] 下单 {0} 手，当前已成交 {1} 手；本周期按 {0} 手计算保护价与 TP1 数量，"
                    + "保护单数量若超出实际持仓会由手数同步自动收敛。", plannedQuantity, quantity));

            // TP1 只在建仓这一拍生效一次：先取出并清零，避免后续周期复用旧价格。
            double tp1Price = pendingTp1Price;
            int tp1Quantity = (plannedQuantity + 1) / 2;
            pendingTp1Price = 0;

            if (HasActiveOurExitLegs())
            {
                pendingBracketCreation = false;
                isManagingPosition = true;
                managedSide = side;
                bracketIssuedForCurrentPosition = true;

                foreach (Order order in GetAccountOrdersSnapshot())
                {
                    if (!IsOurOrder(order) || !IsActiveOrPendingState(order.OrderState))
                        continue;
                    if (IsChangeableState(order.OrderState))
                    {
                        TrackCurrentBracketOrderReference(order);
                        CaptureConfirmedManagedPrice(order);
                    }
                    if (order.Name == stopOrderName && IsValidPrice(order.StopPrice))
                        managedStopPrice = RoundToTick(order.StopPrice);
                    else if (order.Name == targetOrderName && IsValidPrice(order.LimitPrice))
                        managedTargetPrice = RoundToTick(order.LimitPrice);
                }

                Log("[保护单创建跳过] 检测到本实例仍有活动保护单，改为接管现有保护单（沿用其当前价格），不重复提交。");
                if (tp1Price > 0)
                    Log("[TP1 未提交] 本周期改为接管现有保护单，不再新建 TP1；如需 TP1 请在 Orders 标签手动下单。");
                return;
            }

            try
            {
                int stopTicks = CalculateDistanceTicks(stopLossRiskAmount, plannedQuantity, "初始止损");
                int targetTicks = CalculateDistanceTicks(takeProfitTargetAmount, plannedQuantity, "初始止盈");
                double tickSize = instrument.MasterInstrument.TickSize;
                double stopPrice = side == MarketPosition.Long
                    ? instrument.MasterInstrument.RoundToTickSize(averagePrice - stopTicks * tickSize)
                    : instrument.MasterInstrument.RoundToTickSize(averagePrice + stopTicks * tickSize);
                double targetPrice = side == MarketPosition.Long
                    ? instrument.MasterInstrument.RoundToTickSize(averagePrice + targetTicks * tickSize)
                    : instrument.MasterInstrument.RoundToTickSize(averagePrice - targetTicks * tickSize);
                OrderAction exitAction = side == MarketPosition.Long ? OrderAction.Sell : OrderAction.BuyToCover;
                string oco = "PMOCO_" + instanceToken + "_" + Guid.NewGuid().ToString("N");

                // ===== TP1（第一止盈）=====
                // 独立订单，OCO 留空：与常规 SL/TP 不同组。TP1 成交不会连带撤销 SL/TP，
                // SL/TP 成交也不会连带撤销 TP1。
                // v13.11：先评估并创建 TP1，再把它的手数从主 TP 里分出去（见下方 targetQuantity）。
                // 否则「持仓 + SL + 主 TP + 独立 TP1」的券商敞口是 q + ceil(q/2)（6 手 = 9），
                // 超过 FundedNext Flex 150K 的 8 手上限会被拒（Tradovate 按 exposure 计，Rule #5257）。
                int splitTargetQuantity = plannedQuantity - tp1Quantity;
                bool canSplitTarget = splitTargetQuantity > 0;   // 1 手时 1−1=0 → 不拆

                Order tp1 = null;
                if (tp1Price > 0 && tp1Quantity > 0)
                {
                    // 价格护栏：TP1 不得落在"提交即可成交"的一侧，否则一挂出去就会把仓位平掉。
                    bool tp1Safe = true;
                    string tp1GuardReason = string.Empty;
                    if (side == MarketPosition.Long && IsValidPrice(lastBid) && tp1Price <= lastBid)
                    {
                        tp1Safe = false;
                        tp1GuardReason = string.Format("TP1={0} 不高于当前买价 {1}，提交即成交，不属于第一止盈位", tp1Price, lastBid);
                    }
                    else if (side == MarketPosition.Short && IsValidPrice(lastAsk) && tp1Price >= lastAsk)
                    {
                        tp1Safe = false;
                        tp1GuardReason = string.Format("TP1={0} 不低于当前卖价 {1}，提交即成交，不属于第一止盈位", tp1Price, lastAsk);
                    }

                    bool tp1CloserThanTarget = side == MarketPosition.Long ? tp1Price < targetPrice : tp1Price > targetPrice;

                    if (!tp1Safe)
                    {
                        Log("[TP1 未提交] " + tp1GuardReason + "。本次只创建常规 SL/TP。");
                    }
                    else
                    {
                        tp1 = account.CreateOrder(instrument, exitAction, OrderType.Limit, OrderEntry.Automated,
                            TimeInForce.Day, tp1Quantity, tp1Price, 0, string.Empty, tp1OrderName, Core.Globals.MaxDate, null);
                        if (tp1 == null)
                            Log("[TP1 未提交] CreateOrder 返回 null，本次只创建常规 SL/TP。");
                        else if (!tp1CloserThanTarget)
                            Log(string.Format("[TP1 提示] TP1={0} 位于自动止盈 {1} 之外（允许）：主 TP 先成交 {2} 手，剩余 {3} 手由 TP1 平掉；"
                                + "若仓位先被止损平掉，会立即撤销 TP1。", tp1Price, targetPrice,
                                canSplitTarget ? splitTargetQuantity : plannedQuantity, tp1Quantity));
                    }
                }

                // 主 TP 数量：只在 TP1 真的创建成功、且拆分后仍 ≥ 1 手时才分出去；否则维持全部数量。
                // 拆分后稳态敞口 = |q − q − (q−t) − t| = q，即回到「持仓手数」本身，不再叠加放大。
                int targetQuantity = (tp1 != null && canSplitTarget) ? splitTargetQuantity : plannedQuantity;

                Order stop = account.CreateOrder(instrument, exitAction, OrderType.StopMarket, OrderEntry.Automated,
                    TimeInForce.Day, plannedQuantity, 0, stopPrice, oco, stopOrderName, Core.Globals.MaxDate, null);
                Order target = account.CreateOrder(instrument, exitAction, OrderType.Limit, OrderEntry.Automated,
                    TimeInForce.Day, targetQuantity, targetPrice, 0, oco, targetOrderName, Core.Globals.MaxDate, null);

                if (stop == null || target == null)
                    throw new InvalidOperationException("CreateOrder 未能创建完整的止损/止盈订单对。");

                ownedOcoIds.Add(oco);
                activeOcoId = oco;
                activeStopOrder = stop;
                activeTargetOrder = target;
                activeTp1Order = tp1;
                managedStopPrice = stopPrice;
                managedTargetPrice = targetPrice;
                expectedStopPrice = stopPrice;
                expectedTargetPrice = targetPrice;
                managedSide = side;
                isManagingPosition = true;
                bracketIssuedForCurrentPosition = true;
                stopLegRepairBlocked = false;
                targetLegRepairBlocked = false;
                otherStopHandledLogged = false;
                otherTargetHandledLogged = false;
                missingStopLoggedForCycle = false;
                missingTargetLoggedForCycle = false;
                lastExitFillUtc = DateTime.MinValue;
                quantitySyncStates.Clear();

                List<Order> bracketBatch = new List<Order> { stop, target };
                if (tp1 != null)
                    bracketBatch.Add(tp1);
                lastBracketSubmitUtc = DateTime.Now;
                account.Submit(bracketBatch.ToArray());

                if (tp1 != null)
                    Log(string.Format("[TP1 已提交] 价格={0} | 数量={1}（= {2} / 2 向上取整）| 主 TP 数量 {2} -> {3}（已从主止盈分出 {1} 手，敞口不再叠加）| 独立订单，不并入 SL/TP 的 OCO 组。",
                        tp1Price, tp1Quantity, plannedQuantity, targetQuantity));

                Log(string.Format("[初始 Bracket 已提交/新周期] OCO={0} | {1} x {2} | SL={3} ({4} ticks / {5:F2}) | TP={6} ({7} ticks / {8:F2}，数量={9})。此后本周期不再按均价重算保护价。",
                    oco, side, plannedQuantity, stopPrice, stopTicks, stopLossRiskAmount,
                    targetPrice, targetTicks, takeProfitTargetAmount, targetQuantity));
            }
            catch (Exception ex)
            {
                bool anyOwnedOrderStillActive = HasActiveOurExitLegs();
                if (!anyOwnedOrderStillActive)
                {
                    isManagingPosition = false;
                    managedSide = MarketPosition.Flat;
                    activeOcoId = null;
                }
                else
                {
                    isManagingPosition = true;
                    managedSide = side;
                    bracketIssuedForCurrentPosition = true;
                    Log("[保护单提交状态不确定] 至少一条本实例保护腿仍处于活动/过渡状态；继续跟踪，不自动重复创建。请检查 Orders 标签。");
                }
                Log("[严重风险] 初始 SL/TP 提交异常，当前仓位可能没有完整保护单：" + ex.Message);
            }
        }

        private int CalculateDistanceTicks(double amount, int quantity, string label)
        {
            if (instrument == null || instrument.MasterInstrument == null || quantity <= 0)
                throw new InvalidOperationException("合约或持仓数量无效，无法计算风险距离。");

            double tickValue = instrument.MasterInstrument.PointValue * instrument.MasterInstrument.TickSize;
            if (double.IsNaN(tickValue) || double.IsInfinity(tickValue) || tickValue <= 0)
                throw new InvalidOperationException("当前合约 PointValue / TickSize 无效。");
            if (double.IsNaN(amount) || double.IsInfinity(amount) || amount <= 0)
                throw new InvalidOperationException(label + "金额必须大于 0。");

            double rawTicks = amount / (tickValue * quantity);
            if (double.IsNaN(rawTicks) || double.IsInfinity(rawTicks) || rawTicks > int.MaxValue)
                throw new InvalidOperationException("计算得到的 Tick 距离超出有效范围。");

            int ticks = (int)Math.Floor(rawTicks + 1e-10);
            if (ticks < 1)
            {
                ticks = 1;
                Log(string.Format("[金额风险警告] {0}预算低于当前持仓 1 Tick 价值；至少使用 1 Tick，实际理论金额将超过预算。", label));
            }

            double actual = ticks * tickValue * quantity;
            Log(string.Format("[金额距离] {0} | {1} | 每手Tick价值={2:F4} | 数量={3} | 预算={4:F2} | 距离={5} ticks | 理论金额={6:F2} {7}",
                label, instrument.FullName, tickValue, quantity, amount, ticks, actual,
                instrument.MasterInstrument.Currency));
            return ticks;
        }

        private void HandleFlatAllFilled()
        {
            if (flatAllFilledHandled)
                return;

            flatAllFilledHandled = true;
            string completedName = flatAllCloseOrderName;

            try
            {
                account.CancelAllOrders(instrument);
                Log(string.Format("[Flat All 成功] 平仓单 {0} 已 Filled；已立即请求撤销该账户该合约的所有活动订单，不等待撤单结果。",
                    completedName));
            }
            catch (Exception ex)
            {
                Log("[Flat All 警告] 平仓市价单已 Filled，但 CancelAllOrders 调用失败：" + ex.Message);
            }

            suppressBracketUntilFlat = !(latestSide == MarketPosition.Flat || latestQuantity <= 0);
            ResetManagedCycleState();
            if (!suppressBracketUntilFlat)
                lastObservedSide = MarketPosition.Flat;

            flatAllBusy = false;
            flatAllStatus = "Close order Filled; CancelAllOrders request sent (not waiting for cancel confirmations).";
            lastStatusMessage = "平仓单已成交；已立即请求取消该合约全部挂单。AddOn 后台监控继续运行。";
            watchdog.Stop();
            PublishSnapshot();
        }

        private void HandleFlatAllFailure(OrderState state, int filled)
        {
            flatAllBusy = false;
            flatAllStatus = "Close order " + state + " - retry available";
            lastStatusMessage = string.Format("平仓单以 {0} 结束，累计成交 {1}。未发送全撤单请求；请再次点击 Flat All，系统会重新读取实际持仓。", state, filled);
            watchdog.Stop();
            Log("[Flat All 失败，可重试] " + lastStatusMessage);

            MarketPosition side;
            int quantity;
            double averagePrice;
            ReadPosition(account, instrument, out side, out quantity, out averagePrice);
            ProcessPositionSnapshot(side, averagePrice, quantity);
            PublishSnapshot();
        }

        private void OnWatchdogTick(object sender, EventArgs e)
        {
            try
            {
                if (disposed)
                {
                    watchdog.Stop();
                    return;
                }

                if (flatAllBusy && flatAllCloseOrder != null)
                {
                    OrderState state = flatAllCloseOrder.OrderState;
                    if (state == OrderState.Filled)
                        HandleFlatAllFilled();
                    else if (state == OrderState.Rejected || state == OrderState.Cancelled)
                        HandleFlatAllFailure(state, flatAllCloseOrder.Filled);
                    else if (state == OrderState.Initialized)
                    {
                        double elapsed = (DateTime.Now - flatAllSubmitTime).TotalSeconds;
                        if (elapsed >= 8 && !flatAllInitializedCancelRequested)
                        {
                            flatAllInitializedCancelRequested = true;
                            try
                            {
                                account.Cancel(new Order[] { flatAllCloseOrder });
                                flatAllStatus = "Close order still Initialized; cancellation requested.";
                                lastStatusMessage = "平仓单尚未确认送达。已请求撤销；在收到终态前不会提交第二张市价单。";
                                Log("[Flat All Initialized 超时] 已请求撤销本地平仓单，等待 Cancelled / Rejected / Filled 确认；不自动重复提交。");
                            }
                            catch (Exception ex)
                            {
                                Log("[Flat All Initialized 撤单请求失败] " + ex.Message);
                            }
                            PublishSnapshot();
                        }
                        else if (elapsed >= 15 && !flatAllInitializedTimeoutLogged)
                        {
                            flatAllInitializedTimeoutLogged = true;
                            flatAllStatus = "Close order state unresolved - blocked for duplicate-order safety";
                            lastStatusMessage = "平仓单状态仍未确认。请在 Control Center 的 Orders 标签核实该单；不要在旧单仍可能成交时重复提交。";
                            Log("[Flat All 状态不明] Initialized 超过 15 秒仍未取得终态。为防止重复市价单，不开放第二次提交；请人工检查 Orders。");
                            PublishSnapshot();
                        }
                    }
                }

                if (flatObservedSince != DateTime.MinValue && !flatAllBusy && configured)
                {
                    MarketPosition liveSide;
                    int liveQuantity;
                    double liveAverage;
                    ReadPosition(account, instrument, out liveSide, out liveQuantity, out liveAverage);

                    if (liveSide != MarketPosition.Flat && liveQuantity > 0)
                    {
                        flatObservedSince = DateTime.MinValue;
                        ProcessPositionSnapshot(liveSide, liveAverage, liveQuantity);
                    }
                    else if ((DateTime.Now - flatObservedSince).TotalMilliseconds >= 500)
                    {
                        FinalizeManagedPositionFlat();
                    }
                }

                // TP1 成交后自动保本：延迟到持仓数量落地后再执行。
                if (autoBePendingUtc != DateTime.MinValue &&
                    (DateTime.Now - autoBePendingUtc).TotalMilliseconds >= AutoBreakevenDelayMs)
                {
                    autoBePendingUtc = DateTime.MinValue;
                    ExecuteAutoBreakevenAfterTp1();
                }

                if (pendingBracketCreation && !flatAllBusy)
                    TryCreatePendingBracket();

                if (!flatAllBusy && flatObservedSince == DateTime.MinValue && !pendingBracketCreation &&
                    autoBePendingUtc == DateTime.MinValue)
                    watchdog.Stop();
            }
            catch (Exception ex)
            {
                TryLogSafe("[看门狗异常] " + ex.Message);
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;

            if (watchdog != null)
            {
                watchdog.Stop();
                watchdog.Tick -= OnWatchdogTick;
            }

            UnsubscribeAccountAndMarketData();
            Log("[AddOn] 后台服务已停止。已提交的订单不会因 AddOn 关闭而自动撤销；请检查账户订单和持仓。");
        }
    }
}
