# NT8 订单管理笔记（Position Manager AddOn）

本文记录 NinjaTrader 8 账户级订单管理的关键事实：订单归属识别、手动改单的语义、成交回调的时序、`OrderId` 的陷阱与安全边界。

所有结论均以本仓库 `NinjaScript.cs` 的实际运行日志为依据，日志片段来自真实成交（MNQ，PAAPEX / Rithmic 通道）。

> **版本对应**：本文对应代码基线 `14dcdde` + `v13.14`（TP1 第一止盈、TP1 成交后自动保本、Move to BE 按字面执行、按下单数量建仓、入场单可观测、面板窗口位置持久化与启动恢复、自动补腿全局关闭、Move to BE 刷新止盈期望价、面板预计盈亏/PnL/选择器并排、订单信息四列对齐、TP1 手数从主止盈分出（避开券商敞口上限）、TP1 成交瞬间不再把主 TP 误加回、TP1 部分成交同样进入防误调窗 + 调小数量不等重试间隔、**两条腿共用静默窗 + 看门狗每秒兜底核对 + 清残留 pendingTp1Price**）。行号为当前版本的近似值，改动后请用方法名检索。
> 文中凡标注「已回退」的设计，指 2026-12-10 曾被实现、随后按用户要求整体回退的方案，仅作知识保留，**不在当前代码中**。

---

## 0. 当前状态一览（先看这一节）

| 类别 | 项目 | 状态 |
|---|---|---|
| 已实现 | 订单归属（订单名主键 + OCO 兜底） | 在用 |
| 已实现 | 单周期闸门 `bracketIssuedForCurrentPosition` | 在用 |
| 已实现 | 数量同步（只改数量、显式携带当前确认价） | 在用 |
| 已实现 | 价格守护 `RunPriceGuard`（4 秒窗口、纠正上限 1 次） | 在用 |
| 已实现 | TP1 第一止盈（独立订单、不并入 OCO 组） | v13.1 新增 |
| 已实现 | TP1 成交后自动保本（延迟 600 ms，复用 Move to BE） | v13.2 新增 |
| 已实现 | TP1 允许挂在自动止盈外侧；SL/TP 成交即撤 TP1 | v13.3 调整 |
| 已实现 | Move to BE 按字面执行（可从更有利价挪回保本） | v13.3 调整 |
| 已实现 | 建仓按「下单数量」计算保护价与 TP1 数量 | v13.4 新增 |
| 已实现 | 入场单终态可见（成交/被拒/被撤）+ 建仓失败清残留 | v13.5 新增 |
| 已实现 | 面板窗口位置/尺寸/最大化记忆，启动按上次状态恢复 | v13.6 新增 |
| 已实现 | **自动补腿全局关闭**：保护腿只在建仓时创建；缺失只提示不重建 | v13.7 变更 |
| 已实现 | Move to BE 时刷新止盈期望价（不再把手动改过的止盈价改回开仓价） | v13.8 修复 |
| 已实现 | 面板显示：仓位行 PnL（浮盈）、各腿预计盈亏、Account/Instrument 并排 | v13.9 新增 |
| 已实现 | 订单信息四列对齐（SL/TP/TP1 名称、数量、价格、预计盈亏按列对齐） | v13.10 新增 |
| 已实现 | TP1 手数从主止盈分出：主 TP = 下单量 − TP1 手数（6 手 → TP 3 + TP1 3） | v13.11 新增 |
| 已实现 | TP1 成交瞬间不把主 TP 误加回（退出腿成交后 1 秒内只禁止「调大主 TP」） | v13.12 修复 |
| 已实现 | 退出腿 `PartFilled` 也进入防误调窗；主 TP / 止损「调小」不等 1.5 秒重试间隔 | v13.13 修复 |
| 已实现 | 静默窗覆盖两条腿（止损调大也挡）；持仓期间看门狗每秒兜底核对数量；清残留 `pendingTp1Price` | v13.14 新增 |
| 已回退 | 成交封闸 `RegisterExitLegFill` / `exitInProgress` | 不在代码中 |
| 已回退 | 价格护栏 `IsExitPriceSafe`（拒发"提交即成交"的腿） | 不在代码中 |
| 已回退 | `CreateFreshOcoId()`（补腿强制新建 OCO ID） | 不在代码中 |
| 已消除 | `Filled` 之后仍可能补腿 → 平仓阶段弹窗（见第 14 节） | v13.7 补腿已关闭 |
| 已消除 | 平仓时"改 OCO 订单失败"模态弹窗 | v13.7 补腿已关闭（历史记录见第 9 节） |

---

## 1. 订单归属识别：三层结构

| 层 | 依据 | 实现 | 职责 |
|---|---|---|---|
| 主键 | 订单名 `PM{instanceToken}SL` / `PM{instanceToken}TP` / `PM{instanceToken}TP1` | `IsOurOrder()`，约 2857 行 | 承担全部归属判定 |
| 补偿层 | 本实例提交过的 OCO ID 集合 `ownedOcoIds` | OCO 自愈登记，约 2266 行 | 名字不匹配时的兜底 |
| 一致性校验 | 方向动作 + 订单类型 | `IsCorrectExitActionForSide()` / `IsCorrectExitOrderForSide()` | 防止同名但语义不符的单被误改 |

`instanceToken` 是服务实例启动时生成的 8 位 GUID 片段（例如 `30ECACD4`），因此不同实例、不同持仓轮次的 SL/TP 名字各不相同，不会误认上一轮的旧单，也不会认到其他实例的订单。

**关键实现细节**：`IsOurOrder()` 对名字匹配的订单直接返回 `true`，OCO 集合只在名字不匹配时生效。也就是说，正常路径下归属判定**完全由订单名决定**，OCO 只是冗余保险。

```csharp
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
```

**TP1 的特殊地位**：TP1 是"本实例的订单"，但**不是"保护腿"**。`IsCorrectExitOrderForSide()` 只认 SL / TP 两种名字，因此 TP1 会被补腿检查、数量同步、价格守护三处全部跳过 —— 这是刻意设计，保证 TP1 不参与原有腿的任何决策（细节见第 10 节）。

**由此带来的一个约束**：任何代码都不得用 `order.Oco == activeOcoId` 之类的比较来筛选"当前保护腿"。一旦某条腿被单独重建、换到新的 OCO 组，幸存腿仍在旧组，按 OCO 过滤就会把它判成"丢失"，进而重复补腿。本仓库当前已无此类过滤，改动时务必保持。

---

## 2. 手动拖价为什么仍能被识别

NinjaTrader 的"拖动止损/止盈线"本质是对**同一张订单**发 `Change`，不是撤销重建。状态序列为 `ChangePending → ChangeSubmitted → Accepted → Working`。

日志证据（同一次持仓中拖动止盈三次）：

```
21:33:22.902  PM30ECACD4TP | ChangePending   | Qty=1 | Limit=26470     | Id=203919389007
21:33:23.128  PM30ECACD4TP | Working         | Qty=1 | Limit=26559.25  | Id=203919389007
21:33:27.530  PM30ECACD4TP | ChangeSubmitted | Qty=1 | Limit=26562.75  | Id=203919389007
21:33:32.024  PM30ECACD4TP | Working         | Qty=1 | Limit=26566.75  | Id=203919389007
```

三次改价，**订单名不变、broker 分配的 OrderId 不变，只有价格变**。因此：

- **识别**：靠 `Name`，拖价完全不影响；
- **价格**：靠 `OrderUpdate` 在确认状态回写"已确认价"（`CaptureConfirmedManagedPrice()`，约 2286 行）。

这一点是整个价格逻辑的基础：正因为价格是会变的属性，才必须把"最后确认价"单独存档。最初的缺陷（把止损从 B 改到 C 后，数量变化时又回到初始价 A）根因就是没有及时更新这份存档，导致"按记忆价重建"取了旧值。

**反例边界**：如果某个通道确实把改单重建成**新订单**（新名字、新 OCO），该单不会被识别为本实例的腿，AddOn 不会接管、修改或撤销它，只会被"同方向已有活动止损单"这条检查看到，从而不再重复补腿。

---

## 3. 成交回调：谁先到，怎么判断"腿被成交"

两个回调都携带成交信息，时效不同：

| 回调 | 事件参数 | 关键字段 | 时效 |
|---|---|---|---|
| `Account.OrderUpdate` | `OrderEventArgs` | `Order.OrderState` = `Filled` / `PartFilled`，`Order.Filled`（累计成交量） | 最早，状态落地即触发 |
| `Account.ExecutionUpdate` | `ExecutionEventArgs` | `Execution.Order`、`Quantity`、`Price`、`ExecutionId` | 稍晚，逐笔成交明细 |

时序证据（一次止盈成交）：

```
21:33:36.458  [订单状态] PM30ECACD4TP | Filled | Qty=1 Filled=1 ...    ← OrderUpdate
21:33:36.460  [保护单补腿] ...                                          ← 当时的错误判断
21:33:36.474  [成交回报] BuyToCover 1 @ 26566.75 | Order=PM30CE...      ← ExecutionUpdate
```

**成交信号比判断动作早 2 毫秒**。信息一直在手上，问题只在于判断逻辑没有读它。

另一晚的同类事故同样成立：`21:16:02.614 Filled → 21:16:02.616 补腿`。

### 判断"是我们的腿被成交"的三步

1. `IsOurOrder(order)` 判定归属；
2. `order.Name == stopOrderName || targetOrderName` 区分是哪条腿；
3. `order.OrderState == Filled`，或 `PartFilled` 且 `order.Filled > 0`，即"这条腿已被成交消耗"。

### 两个必须注意的细节

- **`PartFilled` 时订单仍然活着**。剩余保护量 = `Quantity - Filled`。此时不能简单当作"腿没了"，否则会误补一张多余的保护单。
- **`Filled` 是终态，订单仍留在 `Account.Orders` 里**。因此任何"扫描账户订单"的代码都必须按状态过滤（现有 `IsActiveOrPendingState()` 已在做），否则会把已成交单当成活动单，导致永远认为"已有保护"而不再补腿。

### 结论

识别"腿被成交"没有技术障碍。缺的只是一条规则：

> **腿是被成交掉的，不是丢失的，所以不该补。**

`EnsureManagedBracketCoverage()` 的判定只看"腿是否处于活动状态"，`Filled` 被当成缺失，所以成交后会立刻补腿 —— 补出来的退出单落在已空仓或正在平仓的账户上，成交即反向开仓。

2026-12-10 曾用"成交封闸 + 价格护栏"两道防线处理该问题，随后整体回退；**当前基线仍是上述原始逻辑**，因此这条风险仍在，见第 8 节 P1。

---

## 4. `OrderId` 不能当身份主键

同一张订单在不同阶段有**两个不同的 Id**，日志可直接看到：

```
Initialized  Id=a043b2f139954156a16da8b2fb8eed48    ← NT8 本地分配的 Id
Submitted    Id=203919389007                        ← broker 分配的 Id
```

因此：

- **身份**：只能用 `Name`（主键）+ `ownedOcoIds`（兜底）；
- **`OrderId`**：只能用于"同一张单在同一阶段内的尝试计数、日志对账"这类辅助用途。

### 代码中的实际用法（避免误解为自相矛盾）

`QuantitySyncKey()`（约 2556 行）：

```csharp
private string QuantitySyncKey(Order order)
{
    if (order == null)
        return string.Empty;
    return string.IsNullOrEmpty(order.OrderId) ? order.Name + "|" + order.Quantity : order.OrderId;
}
```

它只用作 `quantitySyncStates` 字典的键（记录尝试次数与限流时间），**不参与归属判定**。这与"`OrderId` 不能当身份主键"并不冲突：身份决定"这张单是不是我的"，键决定"这张单这次改单试了几次"，两者是不同的问题。

### 已知副作用（可接受，但要知道）

`Initialized → Submitted` 时 `OrderId` 发生变化，计数状态会换键，`Attempts` 归零。也就是说，`MaxQuantitySyncAttemptsPerTarget = 3` 在一次状态跃迁后可能被重置一次，极端情况下总尝试次数接近 6 次。

- 影响：仅节流精度，不影响归属判定与安全性；
- 若需要严格限流：把键改为与阶段无关的稳定值，例如 `Name + "|" + Quantity`，或同时保留 `Name` 作为前缀。

---

## 5. 安全边界（有意为之，不要"优化"掉）

1. **不接管手动单**：你在图表上手动撤掉自动止损、再自己挂一张，那张单的名字是 NT8 自动生成的（如 `Stop1`），不会被识别为本实例的腿，AddOn 不修改、不撤销它。
2. **同名但语义不符不认**：多头只认 `Sell`，空头只认 `BuyToCover`；止损腿必须是 `StopMarket` / `StopLimit`，止盈腿必须是 `Limit`。
3. **只撤自己创建的**：`CancelAllOwnedBracketOrders()`（约 2798 行）只处理 `IsOurOrder` 为真的订单。
4. **唯一例外**：`Flat All` 调用 `Account.CancelAllOrders(Instrument)`，会撤销该账户该合约的**全部**活动订单，包括手动限价单与其他策略订单。这是产品设计选择，需在操作前明确知晓。
5. **不保证零延迟保护**：所有创建、改单、撤单都需要账户连接、经纪商与交易所确认；拒单或连接故障必须以日志与 Orders 标签为准。

---

## 6. 代码位置速查（对应 v13.14）

| 方法 | 近似行号 | 职责 |
|---|---|---|
| `Log` | 2318 | 面板日志 + Output 输出 |
| `AllowOrderOperation` | 2359 | 全局限流（60 秒 20 次） |
| `ProcessPositionSnapshot` | 2590 | 持仓快照总入口；周期切换、数量同步、补腿调度 |
| `ProcessOrderUpdate` | 2730 | 订单事件入口；OCO 自愈登记、价格守护、价格捕获、TP1 自动保本排队、止损腿成交即撤 TP1、退出腿成交时间戳（`Filled`/`PartFilled`） |
| `HandleEntryOrderUpdate` | 2825 | 入场单终态可见性（Filled/Rejected/Cancelled） |
| `ClearPendingEntry` | 2844 | 建仓失败时清 pendingEntryQuantity / pendingEntryOrder / **pendingTp1Price（v13.14）** |
| `CaptureConfirmedManagedPrice` | 2893 | 记录经纪商确认后的工作价（记忆价） |
| `RunPriceGuard` | 2936 | 价格守护：改单后工作价偏离已确认价则纠正一次 |
| `SynchronizeOwnedBracketQuantity` | 3027 | 只改数量，显式携带当前确认价；建仓成交中暂停；**v13.11：主 TP 期望数量 = 持仓 − 活动 TP1 剩余手数，止损仍 = 持仓；v13.12/13.13/13.14：退出腿（含 PartFilled）成交后 1 秒内两条腿都只禁止调大** |
| `GetActiveTp1RemainingQuantity` | 3004 | 活动/过渡中 TP1 的剩余手数（Quantity − Filled）；主 TP 同步与「止盈腿缺失」判定用它 |
| `SynchronizeTp1Quantity` | 3131 | TP1 数量只向下收敛（不得超过持仓） |
| `ArmAutoBreakevenAfterTp1` | 3184 | TP1 成交后排 600 ms 自动保本 |
| `ExecuteAutoBreakevenAfterTp1` | 3195 | 调用 `MoveStopToBreakeven(false, …)` 并记录结果 |
| `CancelTp1AfterPositionClosed` | 3218 | **v13.11 起只在止损腿 Filled（吃干净仓位）时撤 TP1**；TP 成交不再撤 TP1（剩余仓位由 TP1 平掉） |
| `MoveStopToBreakeven` | 2100 / 2106 | 面板入口 / 带 `allowLoosen` 的实现 |
| `QuantitySyncKey` | 3293 | 尝试计数键（`OrderId`） |
| `ShouldAttemptQuantitySync` | 3302 | 重试闸门；**v13.13：`desired < 当前挂单数量`（调小）不等 1.5 秒间隔** |
| `EnsureManagedBracketCoverage` | 3345 | 保护腿覆盖检查；**v13.7 起补腿分支被常量关闭**，只做价格登记与缺失提示；**v13.11：TP1 剩余覆盖持仓时不算「止盈腿缺失」** |
| `CancelAllOwnedBracketOrders` | 3573 | 只撤本实例订单（含 TP1） |
| `HasActiveOurExitLegs` | 3602 | 是否仍有本实例活动订单 |
| `IsOurOrder` | 3632 | 归属判定（订单名主键） |
| `ResetManagedCycleState` | 4143 | 周期重置 |
| `FinalizeManagedPositionFlat` | 4181 | 空仓确认后的收尾 |
| `TryCreatePendingBracket` | 4193 | 待建 bracket 调度 |
| `CreateInitialBracketOrders` | 4246 | 新持仓周期建立初始 SL/TP（+ TP1）—— **唯一**创建腿的地方；**v13.11：TP1 成功创建时主 TP 数量 = 下单量 − TP1 手数** |
| `HandleFlatAllFilled` | 4452 | Flat All 成交后的全撤流程 |
| `OnWatchdogTick` | 4499 | 看门狗（250ms tick）：Flat All 终态 / 空仓确认 / 自动 BE / 待建 bracket / **v13.14 每秒数量兜底核对** |

**自动补腿开关（v13.7）**

| 项 | 值 / 位置 | 说明 |
|---|---|---|
| `AutoRepairMissingLegsEnabled` | `false`，1652 行 | 置 `true` 可恢复旧补腿行为（不推荐：见第 14 节） |
| `ExitFillQuietMs` | 2000，1654 行 | 退出腿刚成交 / 刚提交建仓的两个 2 秒静默窗（避免误报「保护腿缺失」） |
| `ExitFillQuantitySyncQuietMs` | 1000，1659 行 | **v13.12 / v13.14**：退出腿 Filled/PartFilled 后 1 秒内两条腿都禁止「调大」（防快照滞后把数量算大） |
| `QuantityRecheckIntervalMs` | 1000，1664 行 | **v13.14**：看门狗数量兜底核对间隔（持仓期间每秒核对一次期望 vs 实际） |
| `lastExitFillUtc` | 2789 赋值（`Filled` 与 `PartFilled` 都写） | 任一退出腿 `Filled`/`PartFilled` 时记录 |
| `lastBracketSubmitUtc` | 4392 赋值 | 建仓 bracket 提交时记录 |

**面板窗口位置（v13.6）**

| 方法 | 近似行号 | 职责 |
|---|---|---|
| `TryAutoOpenPanel` | 101 | 启动后按「上次开着」恢复窗口（Manager 未就绪最多重试 20 次） |
| `OpenWindow` | 162 | 建窗并立即记录一次位置；取消待提交的「已关闭」 |
| `ShouldReopen` | 180 | 读取 `WindowWasOpen` |
| `ApplyPersistedPlacement` | 255 | 恢复位置/尺寸/最大化，并把标题栏夹回虚拟桌面 |
| `PersistPlacement` | 294 | 用 `RestoreBounds` 落盘（500 ms 去抖，值未变不写） |
| `CommitClosedState` | 380 | 延迟 1.5 秒写 `WindowWasOpen=false`；退出流程中跳过 |
| `GetWindowPlacement` / `SaveWindowPlacement` | 3914 / 3927 | 服务层读写（与风险参数同文件、单一写入点） |
| `LoadSettings` / `SaveSettings` | 3969 / 4058 | 解析与写入 `WindowLeft/Top/Width/Height/Maximized/WasOpen` |

---

## 7. 防护现状：价格守护在，封闸与护栏已回退

### 7.1 价格守护（在用）

`RunPriceGuard()` 处理的是"改单被经纪商按旧价重建"这类问题：数量同步或 Move to BE 之前，`SnapshotExpectedPricesForGuard()` 冻结两条腿的**实盘工作价**作为期望值；改单后 `PriceGuardWindowSeconds = 4` 秒内，若某条腿的工作价偏离期望值，立即 `Change` 纠正，纠正上限 `MaxPriceGuardCorrections = 1`（避免与用户手动改价互斗）。

要点：期望值一律取**实盘工作价**，绝不取可能落后的记忆价，否则会把你刚手动改的价"纠正"回旧价。

### 7.2 成交封闸（已回退，设计保留）

`RegisterExitLegFill()` 曾在 `ProcessOrderUpdate` 中、任何持仓读取之前执行：该单是本实例 SL/TP 腿且 `Filled >= latestQuantity` 时置 `exitInProgress`，禁止补腿 / 数量同步 / 新建 bracket，并按成交量推算剩余仓位为 0 时立即撤残余腿。封闸寿命 `ExitGateMaxSeconds = 2` 秒，超时未确认空仓则解除。

结论有效、代码已移除。若要重新引入，注意 `PartFilled` 且仍有剩余仓位时不要封闸，否则后续加仓不再同步保护数量。

### 7.3 价格护栏（已回退，设计保留）

`IsExitPriceSafe()` 曾拦截"提交即可成交"的退出单：

| 方向 | 腿 | 安全条件 |
|---|---|---|
| 多头 | 退出 Limit（止盈） | 价格 **严格高于** Bid |
| 多头 | 退出 Stop（止损） | 价格 **严格低于** Bid |
| 空头 | 退出 Limit（止盈） | 价格 **严格低于** Ask |
| 空头 | 退出 Stop（止损） | 价格 **严格高于** Ask |

无有效 Bid/Ask 时放行（否则行情订阅异常会导致完全无法建立保护）。当前仅 TP1 保留了同类内联检查（见第 10 节），SL/TP 无此护栏。

---

## 8. 已知缺口

| 级别 | 缺口 | 说明 |
|---|---|---|
| ~~P1~~ | ~~`Filled` 之后仍可能补腿~~ | **v13.7 已消除**：自动补腿关闭，`Filled` 瞬间不再发起任何订单。见第 14 节。 |
| ~~P1~~ | ~~补腿复用 OCO ID~~ | **v13.7 已消除**：补腿分支不再可达，不存在复用 `activeOcoId` 的提交。见第 14 节。 |
| P2 | 单腿补建后 OCO 分组断裂 | 新腿用新 OCO、幸存腿在旧组，失去"一腿成交自动撤兄弟腿"的交易所级保护，只能靠空仓确认后统一撤单补偿（约 500 ms 空窗）。 |
| P2 | `activeOcoId` 是只写字段 | 全文件仅赋值（2269 / 2747 / 3368 等）、无实际读取用途，建议降级为诊断字段或删除。 |
| P3 | 无 Bid/Ask 时无兜底 | 行情未就绪时 `lastBid` / `lastAsk` 为 0，任何依赖它们的判断都会失效。 |

---

## 9. 已知可接受问题：平仓时的"改 OCO 订单失败"弹窗

> **v13.7 更新：本节所述问题已不再适用。** 该现象的根因（补腿复用 OCO ID）代码路径已关闭，详见第 14 节。保留此节仅作历史记录。

**用户判定（2026-12-10）**：可以接受。理由是在交易（开仓、持仓、改价、减仓）过程中订单逻辑没有出现重大错误，异常只集中在平仓这一收尾环节。

| 项 | 内容 |
|---|---|
| 现象 | NT8 弹出模态错误框，内容与"改单 / OCO"失败相关，出现在平仓前后 |
| 类别 | 第 11 节表中的 **B 类**：经纪商/NT8 对改单或提交请求的拒绝，走事件通道，`try/catch` 拦不到 |
| 最可能成因（推断，未最终确认） | 平仓阶段 `Filled` 被判定为"腿丢失" → 触发补腿 → 补腿复用 `activeOcoId`（第 8 节 P1 两项叠加）→ 通道拒单 → 弹窗 |
| 如何验证该推断 | 看弹窗前是否紧邻 `[保护单补腿]` 与 `[订单状态] … | Rejected |`；若两者同时出现，基本可确认 |
| 影响面 | 仅收尾阶段的相关请求被拒；仓位已平或正在平，不产生错误持仓。**若弹窗出现在正常持仓阶段（非平仓），需重新评估** |
| 可选修复方向（未实施） | ① 平仓阶段禁止补腿（即封闸）；② 补腿强制新建 OCO ID；③ 二者都做，弹窗应消失 |

> 结论：这是**已知且可接受**的噪音，不是订单逻辑错误。但它是第 8 节两项 P1 的症状，治症状不等于治病因 —— 真正需要解决的是"平仓阶段为什么会想到要补腿"。

---

## 10. TP1 第一止盈（v13.1 新增，v13.2 加自动保本，v13.3 放开位置限制）

**定位**：可选的第一个止盈位，只填价格，数量自动推算。目的是在主止盈之前先减掉一半仓位，而不影响原有的 SL / TP 逻辑。

| 项 | 设计 |
|---|---|
| 订单名 | `PM{instanceToken}TP1` |
| 创建时机 | 只在 `CreateInitialBracketOrders()`（建仓那一拍）提交一次，之后不补单、不改价 |
| 数量 | `(下单数量 + 1) / 2` 整数除法 = 向上取整（3→2、4→2、1→1）。**v13.4 起用 ticket 的下单量，不是建仓瞬间的已成交量**。**v13.11 起这部分的量从主 TP 里分出去**：主 TP 初始数量 = 下单量 − TP1 手数（6 手 → TP 3 + TP1 3）；1 手不拆 |
| OCO | **留空**。与 SL/TP 不同组：TP1 成交不连带撤 SL/TP，SL/TP 成交也不连带撤 TP1 |
| 未填价格 | 价格为 0 或留空 → 不下 TP1 单 |
| 输入框清空 | 市价单提交成功后 `tp1InputResetToken++`，UI 比对快照后把输入框置 0 |
| 是否参与腿逻辑 | **本身不参与**。`IsCorrectExitOrderForSide()` 不认 TP1，补腿 / 数量同步 / 价格守护对 TP1 订单本身都不改单（只有 `SynchronizeTp1Quantity` 在持仓小于 TP1 手数时把它改小）。**v13.11 起主 TP 的数量同步会减去活动 TP1 的剩余手数**（见第 17 节） |
| 数量收敛 | `SynchronizeTp1Quantity()`：持仓减少到小于 TP1 数量时把 TP1 改小，避免多卖出手数造成反向开仓（只向下收敛） |
| 成交后动作 | **自动保本**：TP1 进入 `Filled` 后 600 ms，把本实例止损推到 `均价 ± BE Offset`（v13.2） |

### 自动保本的三个设计点（v13.2）

1. **延迟 600 ms 而不是立即执行**。TP1 的 `Filled` 回调早于 `Account.Positions` 更新（滞后 25~500 ms），立即改单会读到旧数量。
2. **直接复用 `MoveStopToBreakeven(allowLoosen, out message)`**，因此继承它的护栏：持仓方向必须与受管方向一致（否则平仓后仍会去改止损）、必须有有效 Bid/Ask、目标价不得越过市价（Long 必须低于 Bid，Short 必须高于 Ask —— 否则止损一挂就成交，可能开出反向仓）。
3. **每个持仓周期只做一次**（`autoBeDoneForCycle`），周期重置时复位。若 TP1 一次吃掉整仓（数量=1 时 `ceil(1/2)=1`），仓位已空，`MoveStopToBreakeven()` 会以"持仓为空或方向不符"拒绝执行，日志记 `[TP1 自动保本] 未执行：…`。

### 为什么用「下单数量」而不是「已成交量」（v13.4）

市价单会分批成交：实测 `SellShort x 3` 先回报 2 手，**约 15 ms 后**才回报第 3 手。建 bracket 的动作发生在第一个 `PartFilled` 上，若按当时的持仓量计算，会同时错两处：

| 后果 | 按已成交量（2 手） | 按下单量（3 手） |
|---|---|---|
| TP1 数量 | 1 手（`ceil(2/2)`） | **2 手** |
| 止损距离 | 50 ticks（$50 ÷ 2 手 ÷ $0.5） | **33 ticks** |
| 补满 3 手后的实际风险 | $75（超预算 50%） | **$49.5** |

因此 `CreateInitialBracketOrders()` 用 `pendingEntryQuantity`（ticket 的下单量）计算，而不是快照里的 `quantity`。日志会写 `[建仓数量] 下单 3 手，当前已成交 2 手；本周期按 3 手计算…`。

配套的两条保护：

1. **建仓单成交期间（≤3 秒）暂停手数同步与 TP1 收敛**。否则会先按 2 手把保护腿减到 2、再按 3 手加回 3，产生改单抖动，且中间一瞬保护量偏小。
2. **若最终成交少于下单量**（部分撤销/拒单），保护腿数量由既有的手数同步自动向下收敛；`SynchronizeTp1Quantity()` 也只向下收敛。

**`allowLoosen` 的两套语义（v13.3）**：

| 入口 | 参数 | 行为 |
|---|---|---|
| 面板 `Move to BE` 按钮 | `true` | **字面意思**：即使当前止损比保本更有利，也挪到保本；日志追加"保护幅度变大" |
| TP1 成交后自动保本 | `false` | 只在能**收紧**时动手，绝不把用户已拖到的更有利止损拉回保本 |

**已知限制**：若保本执行时行情尚未订阅（Bid/Ask 无效），会放弃本次自动保本且不重试，需手动点 `Move to BE`；日志会给出原因。

**两条硬性拒绝条件**：

1. 价格不得落在可立即成交一侧（Long: 高于当前 Bid；Short: 低于当前 Ask）。
2. 已有持仓时（加仓 / 反向）不记录 TP1，只有在"从空仓开新仓"时生效。

**TP1 与主止盈的相对位置（v13.3 起放开）**：原规则要求 TP1 必须比自动止盈更靠近开仓价，否则拒发。该限制已取消 —— TP1 可以挂在止盈外侧。**v13.11 起主 TP 手数 = 持仓 − TP1 手数**：若 TP 先成交（主 TP 在外侧或跳空），剩下的仓位正好等于 TP1 手数、由 TP1 平掉，因此「TP 成交」不再撤销 TP1；只有止损腿 Filled（吃干净整个仓位）才由 `CancelTp1AfterPositionClosed()` 立即撤掉 TP1。日志会提示 `[TP1 提示] TP1 位于自动止盈之外（允许）…`。

**为什么敢不用 OCO**：TP1 与 SL/TP 不同组，因此二者互不连带。TP1 成交不会误撤 SL/TP；仓位被止损吃干净后由 `CancelTp1AfterPositionClosed()`（成交瞬间）与 `CancelAllOwnedBracketOrders()`（空仓确认后，`IsOurOrder` 已包含 TP1）两道兜底撤单。

---

## 11. 弹窗排查速查

| 现象 | 类别 | 判据 | 处理方向 |
|---|---|---|---|
| 反复弹出、关不掉 | A：代码异常逃逸 | 日志有 `[后台处理异常]` / `[看门狗异常]` / `[调度失败]` | 修那个抛异常的代码路径；入口处 try/catch 兜底 |
| 单次弹出，内容是经纪商理由 | B：订单被拒 | 日志有 `[订单状态] … | Rejected |`，且用新 broker Id 异步回来 | 修"为什么会发出这张会被拒的单"，catch 拦不到它 |
| 弹窗但日志无异常也无拒单 | 平台/连接层 | 无对应日志 | 检查连接、行情源；代码无法拦截 |

**注意**：B 类拒单发生在事件通道而非异常通道，`try/catch` 完全拦不到，只能从"不发出该发的单"入手。

---

## 12. 2026-12-10 代码审查结论与处置

对 v13.4 做了一次静态审查（未编译验证），共 10 项。用户逐条给了处置意见，记录如下。**「已接受」「不考虑」的项目不再修改**；「待评估」的项目尚未决定。

| # | 问题 | 处置 | 依据 |
|---|---|---|---|
| 1 | `pendingEntryQuantity` 在入场单被拒后残留，污染下一次建仓 | **已修复（v13.5）** | 入场单终态时清零 |
| 2 | 补腿复用同一 OCO ID（`repairOco = activeOcoId`） | **已接受，不修** | 与第 9 节的"平仓时改 OCO 失败弹窗"同源；用户明确接受该弹窗 |
| 3 | 无成交封闸，`Filled` 仍可能被当作"腿丢失" | **已接受，不修** | 同上：症状即是那个已被接受的弹窗，交易过程未出现逻辑错误 |
| 4 | 入场单状态全程静默（被拒/被撤无日志） | **已修复（v13.5）** | 只打终态与成交 |
| 5 | `Submit` 抛异常后本地单停在 `Initialized`，程序误判"已有保护" | **关闭** | 只在 Submit 同步抛异常时出现（连接瞬断/合约不可交易），概率低；Flat All 会一并撤掉并复位周期 |
| 6 | 3 秒窗口到期后若仍在分批成交，会出现改单抖动 | **关闭** | 前提是"市价单按全成算"，不存在部分成交 |
| 7 | TP1 与 SL/TP 无 OCO 关联，极端行情下可能同帧成交 | **不考虑** | 用户明确：不考虑极端行情 |
| 8 | 自动保本只认 `Filled`，部分成交不触发 | **预期行为，非缺陷** | 见下 |
| 9 | 补腿用 `positionQuantity`、建仓用 `plannedQuantity`，窗口内可能不一致 | **关闭** | 同第 6 项前提 |
| 10 | "接管现有保护单"分支不校验方向 | **不考虑** | 触发概率极低 |

### 入场单的可见性与清理规则（v13.5）

入场单（`PM{instanceToken}ENTRY###`）在此之前被 `ProcessOrderUpdate` 第一道门直接丢弃，连状态日志都没有。v13.5 起：

| 订单状态 | 动作 |
|---|---|
| `Filled` | 打 `[入场单成交] 名称 \| 已成交/总量 手` |
| `Rejected` | 打 `[入场单被拒绝] …本次未建仓，已清除待建仓数量` |
| `Cancelled` 且 `Filled == 0` | 打 `[入场单被撤销] …` |
| `Initialized` / `Submitted` / `Working` / `PartFilled` | **不打日志**（避免每张单刷 4~5 行） |

清理动作只涉及两个本地字段 `pendingEntryQuantity` / `pendingEntryOrder`，**不创建、不修改、不撤销任何订单**。修掉的缺陷链条是：

> 入场单被拒 → 仓位从未形成 → `ResetManagedCycleState()` 不会执行（三个 flag 全为 false）→ 残留的下单量 3 被下一次建仓读取 → 1 手持仓挂上 Sell 3 的保护单 → 止损触发后净空 2 手。

**边界**：按"市价单全成或全拒"的前提，只有 `Filled == 0` 的终态才清理。部分成交后剩余被撤的情况不处理 —— 此时 bracket 已按下单量建好，剩余量由手数同步收敛。


### 关于第 8 项：TP1 必须完全成交才做 BE（明确的期望行为）

这是用户要的语义，代码现状即如此，**不要"优化"成部分成交也触发**：

- 触发条件严格为 `order.Name == tp1OrderName && order.OrderState == OrderState.Filled`（`ProcessOrderUpdate`）。
- `PartFilled` 不触发；TP1 部分成交后剩余被撤（`Cancelled`）也不触发。
- 原因：TP1 的数量是 `ceil(下单量/2)`，只有全部成交才代表"第一止盈位已经兑现"，此时把止损推到保本才有意义。部分成交时仓位结构还在变，推保本会让止损位置与真实风险错配。

### 关于第 2、3 项：为什么接受

这两项的可见症状就是第 9 节记录的模态弹窗：平仓阶段 `Filled` 被判为"腿丢失" → 补腿 → 复用 `activeOcoId` → 通道拒单 → 弹窗。用户的判断是：**发生在平仓收尾阶段、不产生错误持仓，可以接受**；交易过程（开仓、持仓、改价、减仓）未出现订单逻辑错误。

因此不要把这两项当作待修缺陷重新提出，除非症状扩散到正常持仓阶段。


## 13. 面板窗口：为什么 workspace 存不住它（v13.6）

**现象**：把面板拖到指定位置 → 保存 workspace → 重启 → 窗口不见了，再打开也回到原来的尺寸。

**根因（有实证，不是推测）**：

| 检查 | 结果 |
|---|---|
| `workspaces\My.xml` 的 `<NTWindows>` 一级节点 | 只有 1 个：`Chart-86e7fc55…` |
| 文件里 `<Class Assembly="NinjaTrader.Gui">` 登记的类型 | 只有 `NinjaTrader.Gui.Chart.Chart` |
| 两个 workspace 文件匹配 "Position Manager" | **0 处** |

NT8 的 workspace 按「可重建的窗口类」序列化，只覆盖它自己通过窗口工厂创建的窗口（Chart、SuperDOM 等）。`new PositionManagerWindow()` 出来的 `NTWindow` 不在这个集合里，保存时被跳过，恢复时也没有重建指令。而代码里唯一调用 `OpenWindow()` 的是菜单点击，`currentWindow` 是 `static`，进程结束即丢失 —— 所以既不会重建，位置也从未落盘（构造函数硬编码 `470×800`）。

**v13.6 的处理**：

1. 位置改由本 AddOn 自己持久化，写进同一个 settings 文件：
   `WindowLeft/Top/Width/Height`、`WindowMaximized`、`WindowWasOpen`。
2. 保存用 `RestoreBounds` 而不是 `Left/Top` —— 最大化状态下 `Left/Top` 是 -8 之类的虚拟值，用它会记错位置。
3. 恢复时把标题栏夹回虚拟桌面范围，副屏拔掉后窗口不会跑到屏幕外。
4. 启动后若 `WindowWasOpen=True`，在首个 ControlCenter 创建后自动重建（`TryAutoOpenPanel`，Manager 未就绪最多重试 20 次）。
5. 「已关闭」延迟 1.5 秒提交，且 `State.Terminated` 会置 `shutdownInProgress` 拦掉这次提交 —— 否则 NT8 退出时关闭窗口会被误记成"用户关掉了面板"，下次启动就不再恢复。
6. 位置本身在拖动/缩放停止 500 ms 后即落盘（去抖），不依赖退出时机；否则 Manager 先被 Dispose 时会丢写。

**验证**：

```
[设置已载入] …
[窗口位置已载入] Left=1180 Top=42 470x800 | 最大化=False | 上次开着=True
[AddOn] 上次退出时面板处于打开状态，正在恢复窗口。
[窗口位置] Left=1180 Top=42 470x800 | 最大化=False | 上次开着=True
```

把面板关掉再重启 NT8，`WindowWasOpen` 应变为 `False`，且不再出现「正在恢复窗口」。

**已知边界**：

- 关窗后 1.5 秒内就退出 NT8，会保留「开着」，下次仍会恢复（无害）。
- 首次运行没有位置记录，用默认 470×800（未强制居中，行为与 v13.5 一致）。

---

---

## 14. v13.7：全局关闭自动补腿（含 12-14 / 12-16 两次卡死的实证）

### 现象与证据（只读核查 `trace.*.txt`、`log.*.txt`、Windows 事件日志）

| 事项 | 12-14 22:51 | 12-16 23:35 |
|---|---|---|
| 平仓腿成交 | SL Filled 2 手 | TP Filled 1 手 |
| 我们的补腿用同一 OCO ID 提交 | .757 创建 → .759 Rejected | .262 创建 → .264 Rejected |
| NT8 的 OCO 联动撤另一腿 | ConfirmPending .756/.760 | CancelPending .268 |
| 撤单终态 `Cancelled` / 仓位 `Flat` 更新 | **均再未出现** | **均再未出现** |
| 之后 | 22:51:47 Flat All 的 `CreateOrder` 有记录但 `Submit0` 从未出现（UI 线程卡在 `account.Submit`） | 44 秒后窗口销毁 |
| 关闭时 | 22:52:18 `ChartControl.Cleanup → BarsSeries.Dispose` 抛 `LockRecursionException` | 23:35:49 同一异常 |
| Windows 结局 | 22:52:33 `AppHangB1`（"Top level window is idle"），进程被系统结束 | 23:36:24 `AppHangB1`，重启 |

**对照组**：`trace` 里 "OCO ID cannot be reused" 自 12-09 起共出现 **31 次**，其中 29 次之后 NT8 照常更新持仓/撤单并在毫秒级继续交易；只有上述 2 次卡死。所以「报错」本身不是充分条件；两次的共同点是 **退出腿成交瞬间，我们的补腿单用同一个 OCO ID 撞上了 NT8 正在处理的 OCO 联动撤单**，之后 NT8 的订单引擎停摆（撤单不确认、仓位不更新、后续 `Submit` 不返回）→ 关闭时图表清理异常 → 系统判定 AppHang。

（该归因为证据链推断，NT8 源码/线程栈不可得；WER 完整挂起报告需管理员权限读取。）

### 改动（v13.7）

1. 新增常量 `AutoRepairMissingLegsEnabled = false`（1567 行）。`EnsureManagedBracketCoverage()` 仍做价格/状态登记，但 `needStop` / `needTarget` 在进入创建逻辑前被强制为 `false` —— **不 CreateOrder、不 Submit**。
2. 补腿代码保留未删（把常量改回 `true` 可恢复），但不推荐：它正是上述卡死和 OCO 复用拒单的唯一来源。
3. 缺失提示有 2 秒静默窗（`ExitFillQuietMs`）：
   - `lastExitFillUtc`：任一退出腿 `Filled` 时记录（2614 行）；
   - `lastBracketSubmitUtc`：建仓 bracket 提交时记录（4039 行）。
   避免「成交瞬间腿已是终态」或「建仓单刚提交尚未进入活动列表」被误报成「保护腿缺失」。
4. 每持仓周期每腿最多提示一次 `[保护腿缺失] … 自动补腿已禁用，不会自动重建；如仍需止损/止盈，请在 Orders 标签人工处理。`
5. 现在**唯一**创建保护腿的地方是 `CreateInitialBracketOrders()`（建仓时一次性创建 SL、TP、TP1）。

### 行为变化（用户需知）

| 场景 | v13.6 及以前 | v13.7 |
|---|---|---|
| 平仓瞬间（SL/TP/TP1 成交） | 会尝试补缺失腿（同 OCO，常被拒） | 不发起任何订单 |
| 手动撤掉一条腿 | 会自动补回 | **不补**，日志提示一次 |
| 入场单提交后某腿被拒 | 2 秒后自动补 | **不补**，日志提示一次 |
| 建仓时创建两条腿（+TP1） | 一样 | 一样 |

---

## 15. v13.8：Move to BE 误把手动改过的止盈价改回开仓价

### 现象（用户实测 2026-12-17 19:27）

1. 19:27:32 用户手动把止盈从 27039 拖到 **27013.25**（TP 进入 Working，Limit=27013.25，正常）。
2. 19:27:40.747 点 **Move to BE**（止损推到 26989.25）。
3. 同一毫秒日志：`[价格守护] PM356430F0TP 的工作价 27013.25 与数量同步前的已确认价 27039 不一致` → `已提交价格恢复改单：TP -> 27039` → 止盈腿被改回开仓价。

### 根因

`MoveStopToBreakeven()` 提交止损改单后只做了：

```csharp
expectedStopPrice = targetStopPrice;
ArmPriceGuard();     // 开启 4 秒价格守护窗口
```

但 **没有刷新 `expectedTargetPrice`**。该字段只在这两处赋值：

- `CreateInitialBracketOrders()`：建仓时写入初始止盈价（本例 27039）；
- `SnapshotExpectedPricesForGuard()`：只在 `SynchronizeOwnedBracketQuantity()`（数量同步）时调用。

本例没有数量同步，所以 `expectedTargetPrice` 仍是 27039。守护窗口一开，`EnsureManagedBracketCoverage()` 遍历到 Working 的 TP（实际 27013.25）→ `RunPriceGuard()` 判为"与已确认价不一致" → 用 `account.Change` 把 TP 改回 27039。

> 注意区分两个字段：`managedTargetPrice` 会被 `EnsureManagedBracketCoverage` 用实盘价静默刷新（所以当时是 27013.25），但守护读的是 `expectedTargetPrice`（仍是旧值）。

### 修复（v13.8）

`MoveStopToBreakeven()` 在 `ArmPriceGuard()` 之前刷新止盈期望价：

- `FindOurLeg(targetOrderName, side)` 有活动止盈腿 → `expectedTargetPrice = RoundToTick(腿的 LimitPrice)`（当前实盘工作价）；
- 没有活动腿 → 退回 `managedTargetPrice`。

其余逻辑未动：止损目标价、数量、护栏、日志。修复后同一场景：`expectedTargetPrice = 27013.25`，守护只校验止损改单本身，不会再碰手动改过的止盈价。

---

## 16. v13.9 / v13.10：面板显示增强（预计盈亏 / PnL / 选择器并排 / 订单信息对齐）

### 1. 仓位行（原 "Long  2 contracts | Avg 27564.5"）

- 去掉 `Avg`；改为 `Long  2 contracts  |  PnL: 金额`。
- **PnL 定义**：按「立刻平仓价」计算的浮动盈亏 —— Long 用 Bid、Short 用 Ask；
  `PnL = (mark − avg) / TickSize × (PointValue × TickSize) × qty`（Short 时价格差取反）。
- 空仓：`PnL: $0`（中性色）；有持仓但 Bid/Ask 未就绪：`PnL: --`；未选账户/合约：只显示
  `No account / instrument selected`（不带 PnL）。
- 颜色：正数绿、负数红，金额不加 `+` 号；最多两位小数、去尾零（`$100`、`-$37.5`、`$0`）。

### 2. 订单信息每行（SL / TP / TP1）

- **v13.10 起为四列对齐表格**（原为 `SL Working | Qty 2 | 27552 | -$100` 纯文本拼接，
  `SL`/`TP`/`TP1` 长度不同导致列错位）：

  ```
  SL Working      Qty 2     27552      -$100
  TP Working      Qty 2   27589.5       $200
  TP1 Working     Qty 1     27576       $100
  ```

  实现：固定 4 列 `Grid`（名称+状态 | `Qty n` | 价格 | 预计盈亏），列宽 `GridLength.Auto` 按最宽内容自动确定，
  价格列与盈亏列右对齐；表格在 `BuildUi` 时一次性创建（最多 3 行 × 4 列），每次快照只更新
  各 `TextBlock` 的 `Text / Foreground / Visibility`；无活动腿时仍显示原单行提示文本。
  快照侧 `BracketLegSnapshot` 额外提供 `Name` / `QtyText` / `PriceText` 三个分列字段（`Text` 保留纯文本）。
- **预计盈亏定义**：该腿**剩余手数**（`Qty − Filled`）全部在该腿价格成交时的盈亏：
  `(exitPrice − avg) / TickSize × 易手Tick价值 × remainingQty`（Short 取反）。
  SL 在亏损侧为负（红），TP / TP1 在盈利侧为正（绿）；若 SL 已被移到均价盈利侧则按实际符号显示绿色。
- 持仓为空或该腿价格无效时显示 `--`（默认色）。
- 只显示仍处于活动/过渡态的腿（与原逻辑一致：Cancelled/Filled/Rejected 不显示）。

### 3. 刷新时机

- 仓位/订单变化：沿用原有快照链路（`ProcessPositionSnapshot` / `ProcessOrderUpdate` → `PublishSnapshot`）。
- 行情变化：`OnMarketDataUpdate` 在 Bid/Ask 变化且**有持仓 + 面板已订阅**时触发
  `PostToDispatcher(PublishSnapshot)`，节流 `PnlRefreshIntervalMs = 200`（≤ 5 次/秒）；
  空仓或面板未打开时不产生额外开销。

### 4. 布局

- `Account` 与 `Instrument` 从上下两行改为**同一排两列**（Grid 1:1，中间留 10px）；
  原长说明 `(use the window link color to sync ...)` 移入 Instrument 标签 ToolTip，标签改为 `Instrument`。

### 5. 代码位置

| 方法 | 近似行号 | 职责 |
|---|---|---|
| `RenderPositionText` | 1123 | 仓位行 Inlines：head + 彩色 PnL |
| `RenderBracketText` | 1148 | 订单信息 Inlines：每腿文本 + 彩色预计盈亏 |
| `GetSnapshot` | 2252 | 组装 `PositionHeadText/PositionPnlText/PositionPnlTone/BracketLegs` |
| `OnMarketDataUpdate` | 2449 | Bid/Ask 变化时节流刷新 PnL |
| `GetBracketSummary` / `GetBracketLegs` / `BuildBracketLeg` | 3711 / 3730 / 3763 | 腿列表与预计盈亏 |
| `GetTickValue` / `TryComputeExitPnl` / `TryGetMarkPrice` / `FormatPnlMoney` | 3789 / 3801 / 3824 / 3832 | 每 tick 价值、盈亏计算、锚定价、金额格式化 |
| `PnlLossBrush` / `PnlProfitBrush` | 435 行附近 | 亏损红 `#F25C5C` / 盈利绿 `#35C759` |

未触碰任何订单逻辑：`CreateOrder/Submit/Cancel/Change` 调用点仍为 7/4/3/4。

---

---

## 17. v13.11：TP1 手数从主止盈分出（避开券商敞口上限）

### 事故（2026-12-30 23:09，FNFTCHYANGLIU10307）

- 账户：**FundedNext Futures Flex $150K 考核号**（Tradovate 接入）。Flex $150K 的合约上限是 **8 mini / 80 micro**（1:10 混用），考核号与通过后的账户同限，限额由 FundedNext 锁定，**不能自助提高**。
- 交易：NQ 03-27，Buy 6 手成交；SL 6、TP 6 已 Accepted；独立 TP1 `Sell 3 Limit @28085.75` → 提交即被拒：
  `Your maximum order quantity has been met ... Limit: 8 Current: 9.0. Scope: all Rule #5257`。
- 23:09:36 用户手动 `Sell 3 Limit @28084.75` → 同样被拒（同一条文本）。

### 规则（Tradovate 按「敞口」计，不是单纯持仓量）

> **敞口 = |当前持仓 + 所有活动挂单的签名手数（全部成交后的最坏净持仓）|**，OCO 的止损腿与止盈腿**各算一张**，不互相抵消。

| 状态 | 计算（多 + / 空 −） | 敞口 | 结果 |
|---|---|---|---|
| Buy 6 成交 | +6 | 6 | 通过 |
| 挂 SL Sell 6（OCO） | 6 − 6 | 0 | 通过 |
| 挂 TP Sell 6（OCO） | 6 − 6 − 6 | 6 | 通过 |
| 挂 TP1 Sell 3（独立） | 6 − 6 − 6 − 3 | **9** | **拒绝** |
| 手动 Sell 3 | 同上 | **9** | **拒绝** |

- 与挂单顺序无关：只挂 TP 时 `|6−6|=0` 不拒；前两张（任序）都通过，**第三张把敞口推过 8 的那张被拒**。程序按 SL → TP → TP1 提交，被拒的恰是可选的 TP1；若顺序反过来，被拒的会是 SL。
- 旧设计下上限换算：不带 TP1 敞口 `= q`（q ≤ 8）；带 TP1 敞口 `= q + ceil(q/2)` → **只有 q ≤ 5 可用**（6 手 = 9 被拒）。

### 改动（v13.11）

1. **建仓拆分**（`CreateInitialBracketOrders`）：先评估并创建 TP1；TP1 **确实创建成功**且 `plannedQuantity − tp1Quantity ≥ 1` 时，
   主 TP 数量改为 `plannedQuantity − tp1Quantity`（6 手 → TP 3 + TP1 3）。拆分后稳态敞口
   `|q − q − (q−t) − t| = q`，回到持仓手数本身，不再叠加。
   未填 TP1 / 被价格护栏拒绝 / `CreateOrder` 返回 null → 不拆，主 TP = 全部数量（原行为）；**1 手不拆**（t=1，主 TP 会被减到 0）。
2. **数量同步**（`SynchronizeOwnedBracketQuantity` + `GetActiveTp1RemainingQuantity`）：
   - 止损：期望剩余 = 持仓（不变）。
   - 主 TP：期望剩余 = **持仓 − 活动 TP1 的剩余手数**（`Quantity − Filled`）；下限 1。
     TP1 被拒 / 被撤 / 全部成交后该值为 0 → 主 TP 自动补回全部持仓（但这会在 TP1 成交瞬间
     遇到持仓快照滞后而误加回，v13.12 已加保护，见第 18 节）。
     不能沿用「TP = 持仓」：那会在建仓后第一拍把主 TP 从 3 改回 6，等于撤销拆分。
3. **撤 TP1 的判定**（`CancelTp1AfterPositionClosed`）：改为**只在止损腿 `Filled`（它恒等于持仓，成交即吃干净仓位）时**撤销 TP1。
   TP 成交不再撤 TP1 —— 拆分后主 TP 全部成交剩下的仓位正好是 TP1 的手数，由 TP1 接手平掉。
4. **缺失提示**（`EnsureManagedBracketCoverage`）：TP1 剩余手数 ≥ 持仓时，主 TP 不在活动列表不算「止盈腿缺失」，避免 TP 成交 2 秒后误报。

### 6 手 + TP1 3 手的执行路径

| 事件 | 仓位 | SL | 主 TP | TP1 | 说明 |
|---|---|---|---|---|---|
| 建仓后 | 6 | 6 | 3 | 3 | 敞口 `|6−6−3−3|=6` |
| TP1 成交 3 | 3 | 6→3（同步） | 3 | 0 | 自动 BE（600 ms 后） |
| 主 TP 成交 3 | 0 | — | 0 | — | 平仓；TP1 已成交无需撤单 |
| 或：主 TP 先成交 3（TP1 在外侧/跳空） | 3 | 3 | 0 | 3 | TP1 平掉剩余 3；不再误撤 TP1 |
| 或：止损成交 6 | 0 | 0 | OCO 撤销 | 立即撤 TP1 | `CancelTp1AfterPositionClosed` |

### 日志样例

```
[TP1 已提交] 价格=28085.75 | 数量=3（= 6 / 2 向上取整）| 主 TP 数量 6 -> 3（已从主止盈分出 3 手，敞口不再叠加）| 独立订单，不并入 SL/TP 的 OCO 组。
[初始 Bracket 已提交/新周期] OCO=... | Long x 6 | SL=28072.25 (33 ticks / 1000.00) | TP=28093 (50 ticks / 1500.00，数量=3)。
```

### 边界与残余

- **TP1 被拒 / 被撤**：`tp1Remaining` 归零 → 主 TP 由数量同步从 3 补回 6（自动恢复满仓止盈）；上限内（敞口 = 6）可通过。
- **未填 TP1 / 护栏拒绝 / CreateOrder 失败**：不拆，主 TP = 全部数量，与原行为一致。
- **1 手**：TP1 1 手 + TP 1 手（不拆），敞口 2。
- **持仓被非 TP1 手段减到小于 TP1 剩余手数**：主 TP 至少保留 1 手（残余超量 ≤ 1 手；旧设计同场景超量更大）。
- **市价单分批成交时 bracket 在成交完成前就被券商风控检查**：属既有成交时序问题；本改动已把稳态敞口从 `q + ceil(q/2)` 降到 `q`。
- **若将来把 `AutoRepairMissingLegsEnabled` 改回 `true`**：补腿分支仍按 `positionQuantity` 各建一条腿，未按拆分口径处理，启用前需先改造（当前为 `false`，不可达）。

---

## 18. v13.12：TP1 成交瞬间主 TP 被错误从 3 改回 6（持仓快照滞后竞态）

### 现象（2026-12-31 00:13 实测，MNQ 6 手，TP1 3 手 @27898）

```
00:13:17.495 [订单状态] PM…TP1 | Filled | Qty=3 Filled=3 Limit=27898
00:13:17.496 [TP1 自动保本] 检测到 TP1 成交，600 毫秒后把止损推到保本（等待持仓数量落地）。
00:13:17.498 [纯数量改单已提交] PM…TP | Qty 3->6 | Filled=0 | 显式保留价格=27907.75   ← 错
00:13:17.499 [纯数量改单已提交] PM…SL | Qty 6->3 | Filled=0 | 显式保留价格=27875.75   ← 对
00:13:17.499 [持仓快照/OrderUpdate/ChangePending] Long x 3 Avg=27895.5
```

TP1 成交后仓位应为 3，主 TP 应保持 3 手；实际主 TP 被 `Change` 成 6 手（约 360 ms 后 Accepted/Working）。

### 根因（与 v13.8 同一类「事件早于快照」）

1. TP1 的 `Filled` 事件被 `ProcessOrderUpdate` 处理时，代码末尾用 `ReadPosition()` 取持仓 → **`Account.Positions` 尚未更新，仍返回 6**（与 TP1 Filled 同一毫秒；`[持仓快照/OrderUpdate/Filled]` 因签名相同被去重，日志无此行）。
2. `ProcessPositionSnapshot(Long, 6)` → `SynchronizeOwnedBracketQuantity(Long, 6)`：
   `GetActiveTp1RemainingQuantity()` 此时为 **0**（TP1 已 Filled，剩余 3−3=0）→ 主 TP 期望 = `6 − 0 = 6` → 提交 `TP Qty 3 -> 6`。
3. 几毫秒后权威快照 `Long x 3` 到达，本次改单已是 `ChangePending`（`IsChangeableState` 为 false）被跳过；
   之后 `TP Working(Qty 6)` 等事件虽会算出正确目标 3，但 `ShouldAttemptQuantitySync` 的 1.5 秒重试间隔
   （`QuantitySyncRetryDelayMs = 1500`）未到，且随后 SL（已被自动 BE 推到 27895.75）成交 → 仓位归零。**主 TP 再没被改回 3。**
4. 后果：若价格先到 27907.75 而止损未触发，主 TP 会按 **6 手**卖出 3 手持仓 → **反手做空 3 手**。本次是 SL 先成交，OCO 把 TP 撤销，未造成实际损失。

### 修复（v13.12）

- 新增常量 `ExitFillQuantitySyncQuietMs = 1000`（`NinjaScript.cs` 约 1659 行，v13.14 行号）。
- `SynchronizeOwnedBracketQuantity`：计算 `exitFillSettling = lastExitFillUtc 距今 < 1000ms`（`lastExitFillUtc` 在任一条退出腿 Filled 时写入）。
  主 TP 分支算出 `desiredRemaining` 后：
  ```csharp
  int currentRemaining = order.Quantity - order.Filled;
  if (exitFillSettling && desiredRemaining > currentRemaining)
      continue;   // 静默窗内只禁止「调大主 TP」，调小照常
  ```
- 效果：`.498` 那次会得到 desired 6 > current 3 → 跳过；`.499` 权威快照 `Long 3` 到达 → `SL 6→3`，`主 TP 期望 3−0=3 = 当前 3` → 不改单。
- 不影响：止损数量同步（仍 = 持仓）、主 TP 调小、TP1 只向下收敛、TP1 被拒/被撤后主 TP 自动补回全量
  （拒单/撤单不是 Filled，不触发静默窗）、自动保本、价格守护。

### 残余与边界

- 静默窗 1000 ms 覆盖实测滞后（25~500 ms，自动保本取 600 ms），留有约 2 倍余量。若券商持仓快照滞后超过 1 秒
  且期间恰有改单触发同步，理论上仍可能误加；届时可调大该常量。
- 静默窗内「加仓」需要把主 TP 调大的场景会被推迟到窗口结束后的下一次事件；属极小概率（TP1 成交后 1 秒内加仓）。
- 这是 v13.11 拆分公式（主 TP = 持仓 − TP1 剩余）在「持仓快照滞后」时的固有竞态；v13.12 用静默窗堵住。

---

## 19. v13.13：TP1 部分成交误加大主 TP + SL 数量停在 5 导致反手

### 现象（2026-12-31 00:44 实测：SellShort MNQ 6 手，TP1 3 手 @27868→手动改 27872，主 TP 3 手 @27863.5，SL 6 手 @27884.25）

```
00:44:33.827 [订单状态] …TP1 | PartFilled | Qty=3 Filled=1           ← TP1 成交 1 手
00:44:33.828 [纯数量改单已提交] …TP | Qty 3->4 | Filled=0            ← ① 错：主 TP 被加大
00:44:33.832 [纯数量改单已提交] …SL | Qty 6->5                       ← 当时仓位 5，对
00:44:33.850 [订单状态] …TP1 | Filled | Qty=3 Filled=3               ← 剩余 2 手成交，仓位应=3
00:44:34.186..34.198  TP Qty=4 Working / SL Qty=5 Working            ← ② 应改回 TP 3 / SL 3，未发生
00:44:34.594 [Move to BE] 目标价=27875.5（只改价，SL 数量仍 5）
00:44:42.900 [订单状态] …SL | Filled | Qty=5 Filled=5               ← ③ 5 手止损平掉 3 手持仓 → 反手 Long 2
00:44:42.903 [方向反转] 账户方向 Short -> Long；建了新的 Long 2 bracket
```

### 根因（两处叠加）

1. **`lastExitFillUtc` 只认 `Filled`，不认 `PartFilled`** → v13.12 的「退出腿成交后 1 秒内禁止调大主 TP」没生效。
   .827 TP1 `PartFilled`(Filled=1) 时 `ReadPosition` 仍是旧仓位 6（快照滞后），TP1 剩余已变 2 →
   `主 TP 期望 = 6 − 2 = 4` → 提交 `TP Qty 3->4`。
2. **`ShouldAttemptQuantitySync` 的 1.5 秒重试间隔把「调小」也拦掉了**。
   .851 TP1 剩余成交后仓位 5→3，本应 `SL 5→3`、`TP 4→3`；但最近一次改单是 .832（SL 6→5），
   .186–.953 的几次同步距它仅 0.37~1.12 秒，全部被 `QuantitySyncRetryDelayMs = 1500` 静默跳过（不写日志）。
   此后到 42.900 无订单/仓位事件再触发同步 → SL 停在 5 手、TP 停在 4 手。
   止损触发时 5 手 > 3 手持仓 → 反手 Long 2，`StartNewCycleAfterReversal` 当作新周期建了 Long 2 bracket。

### 修复（v13.13）

| 位置 | 改动 |
|---|---|
| `ProcessOrderUpdate` | 退出腿 `PartFilled` 也写 `lastExitFillUtc`（1 秒数量静默窗 + 2 秒缺失提示静默窗生效）。自动保本仍只在 `Filled` 触发（TP1 必须完全成交才做 BE） |
| `ShouldAttemptQuantitySync` | 新增 `isShrink = desiredQuantity < order.Quantity`：调小时**不等 1.5 秒重试间隔**直接提交；调大仍受间隔与每目标 3 次尝试上限限制 |

### 按修复后的代码重放

- .827 TP1 PartFilled → 写 `lastExitFillUtc`，静默窗生效 → 主 TP 期望 4 > 当前 3 → 跳过（不再 3→4）。
- .832 状态 Short 5 → TP 期望 5−2=3=当前；SL 期望 5 → 提交 6→5。
- .850 TP1 Filled（仓位→3）→ 静默窗继续生效，即使读到旧仓位 6 也会被挡。
- 34.198 SL Working 时同步算出 SL 期望 3 < 5 → 调小不等间隔 → 立即提交 `SL 5→3`；主 TP 期望 3 = 当前 3 不改。
- 34.594 自动 BE 只改价；SL 触发时 Qty=3 → 正好平掉 3 手，不反手。

### 残余边界

- 调小绕过 1.5 秒间隔，但仍有 `AllowOrderOperation`（60 秒 20 次）与每目标 3 次尝试上限兜底。
- TP1 部分成交后剩余被**撤**（非成交）时，主 TP 需调大，1 秒静默窗内会被推迟；等下一次事件或窗口结束后再补（只影响上行止盈覆盖，SL 不受影响）。
- 止损/止盈 `PartFilled` 也会写 `lastExitFillUtc`；缺失提示的 2 秒静默窗随之顺延，符合原设计。

---

## 20. 附录：v13.14 改动与历史版本变更记录

### 20.1 v13.14 改动（2026-12-31）

1. **止损腿纳入退出腿静默窗**（`SynchronizeOwnedBracketQuantity`）：v13.12/13.13 只挡主 TP 的「调大」，止损分支直接用快照。
   SL PartFilled 2 手 + 旧快照 6 → `2+6=8` 的改单（12-30 记录）仍然能发。v13.14 起两条腿共用
   `exitFillSettling && desiredRemaining > currentRemaining → 跳过`：静默窗内只禁止调大，调小照常。
2. **数量同步兜底核对（看门狗）**：持仓期间看门狗保持运行（`CreateInitialBracketOrders` 启动，停机条件加 `!isManagingPosition`），
   每 `QuantityRecheckIntervalMs = 1000` 毫秒用 `ReadPosition` 调一次 `SynchronizeOwnedBracketQuantity / SynchronizeTp1Quantity`。
   事件驱动同步若被冷却 / 改单过渡态 / 限流跳过且此后无事件（00:44 的 `SL 5→3` 丢失场景），最多 1 秒后补上；
   静默窗、1.5 秒冷却、每目标 3 次尝试、限流规则全部照旧（一致时无任何动作）。
3. **`ClearPendingEntry` 清 `pendingTp1Price`**（`ResetManagedCycleState` 同步补清）：建仓被拒/被撤（Filled=0）后清掉残留 TP1 价格，
   避免之后用其他方式开仓时自动挂出一张旧价 TP1。
4. **文件头 changelog 迁入本附录**：`NinjaScript.cs` 头部只保留版本号、设计原则与指向本节的说明（原 161 行 → 15 行）。

### 20.2 历史变更记录（v13.1 ~ v13.13，自 `NinjaScript.cs` 文件头逐字迁入）

v13.2 相对 v13.1 的改动（TP1 成交后自动保本）：
  1. TP1 单进入 Filled 后，自动把本实例止损推到保本（均价 ± BE Offset ticks）。
  2. 不是立即执行：延迟 AutoBreakevenDelayMs（600ms）由看门狗触发，等 Account.Positions
     跟上真实数量，避免在"仓位已平但快照仍是旧数量"的窗口里改止损。
  3. 直接复用 MoveStopToBreakeven()，因此继承它的三道护栏：方向必须与受管方向一致、
     必须有有效 Bid/Ask、目标价不得越过市价（否则会一挂就成交）。
  4. TP1 一次吃掉整仓（数量=1 时）不会推保本：仓位已空，MoveStopToBreakeven 会拒绝执行。
  5. 每个持仓周期只自动保本一次（autoBeDoneForCycle），周期重置时复位。

v13.1 相对 v13 的改动（TP1 第一止盈 + 版本号机制）：
  1. 版本号改为「主.次」格式：BuildTag = "v13.1"。此后每次修改递增次版本，
     面板标题、启动日志、设置文件头三处同步变化，编译后即可确认加载的是最新构建。
  2. Order Ticket 新增 TP1 Price 输入框（位于 Quantity 下方）：只填价格，
     数量自动取 ceil(开仓数量 / 2) 并实时显示，无需输入。
  3. TP1 用独立订单提交（OCO 留空），与常规 SL/TP 不同组：TP1 成交不会连带
     撤销 SL/TP；常规 SL/TP 的建单、数量同步、补腿逻辑完全不受影响。
  4. TP1 只在建仓时提交一次（建初始 bracket 时），不补单、不改价；未填价格或填 0
     则不下单。下单成功后 UI 自动清空 TP1 输入框。
  5. 安全约束：TP1 不得落在可立即成交的一侧；持仓减少时 TP1 数量只向下收敛，
     避免成交后把手数打到反向。TP1 允许挂在自动止盈外侧（v13.3 起），
     由"SL/TP 成交即撤 TP1"兜底，不让它变成反向开仓单。

v13.3 相对 v13.2 的改动：
  1. 允许 TP1 价格位于自动止盈之外，不再拒发（原规则：TP1 必须比自动止盈更靠近开仓价）。
     代价是 SL/TP 先成交后 TP1 可能残留，故新增 CancelTp1AfterPositionClosed()：
     SL/TP 成交且已吃干净仓位时，立即撤销 TP1（独立订单，OCO 不会连带撤）。
  2. Move to BE 去掉"已更有利则跳过"的限制：面板按钮按字面意思执行，
     即使当前止损比保本更有利，也会把它挪到保本，并在日志中提示"保护幅度变大"。
  3. TP1 成交后的自动保本仍只在能收紧时动手（allowLoosen = false），
     不会把用户已经拖到的更有利止损拉回保本。

v13.4 相对 v13.3 的改动（按「下单数量」建仓）：
  1. 建 bracket 的数量改用 ticket 的下单量，而不是建仓瞬间的已成交量。
     原缺陷：3 手市价单先成交 2 手，程序按 2 手算 → 止损距离被稀释（$50 摊到 2 手 → 50 ticks
     而非 33 ticks，补到 3 手后实际风险 $75）、TP1 只有 1 手而非 2 手。
  2. 建仓单成交期间（最多 3 秒）暂停手数同步与 TP1 收敛，避免出现"先减后加"的改单抖动，
     以及中间一瞬间保护量偏小。
  3. 若最终成交少于下单量，保护腿数量由手数同步自动向下收敛（既有行为）。

v13.5 相对 v13.4 的改动（入场单可观测性）：
  1. ProcessOrderUpdate 不再静默丢弃入场单（PM{token}ENTRY###）：新增 HandleEntryOrderUpdate()，
     只打「Filled / Rejected / Cancelled」，不打 Initialized/Submitted/Working，避免刷屏。
  2. 入场单被拒或被撤且 Filled == 0 时，清掉 pendingEntryQuantity / pendingEntryOrder 并显式告警。
     修掉的缺陷：建仓失败后残留的下单量会污染下一次建仓（1 手持仓被挂上 3 手的保护单）。
  3. 不新增任何 CreateOrder / Submit / Cancel / Change 调用；SL、TP、TP1 的时序、数量、价格完全不变。

v13.6 相对 v13.5 的改动（面板窗口位置记忆 + 启动恢复）：
  1. 根因：NT8 的 workspace 只序列化它自己用窗口工厂创建的窗口（workspaces\My.xml 的
     <NTWindows> 里只有 Chart 这类条目），AddOn 用代码 new 出来的 NTWindow 不在其中，
     保存 workspace 不会记录它，重启也没有重建指令 —— 表现为"放好位置、保存、重启就没了"。
  2. 窗口位置改由本 AddOn 自己持久化：Left/Top/Width/Height（用 RestoreBounds，最大化时
     也能取到正常态边界）+ 最大化标志 + 上次是否开着，写进同一个 settings 文件。
  3. 恢复时把标题栏夹回虚拟桌面范围：副屏被拔掉后旧坐标不会把窗口丢到屏幕外。
  4. 启动后若上次退出时面板是开着的，则在 ControlCenter 创建后自动重建窗口（只判断一次）。
  5. "已关闭"状态延迟 1.5 秒提交：NT8 退出时会关闭所有窗口，进程结束后该延迟任务不执行，
     因此不会被误写成"上次没开着"。位置本身在拖动/缩放停止 500 ms 后即落盘，不依赖退出时机。
  6. 不触碰订单逻辑：SL/TP/TP1 的建单、数量同步、补腿、价格守护完全不变。

v13.7 相对 v13.6 的改动（全局关闭自动补腿）：
  1. 新增常量 AutoRepairMissingLegsEnabled = false。保护腿（SL/TP）只在建仓时由
     CreateInitialBracketOrders 创建一次；此后任何时点某条腿缺失都不再自动重建。
  2. EnsureManagedBracketCoverage 仍做价格/状态登记（保留既有副作用），但 needStop /
     needTarget 被强制为 false，不再 CreateOrder / Submit。日志只提示一次「[保护腿缺失]」。
  3. 腿的缺失提示有静默窗口（ExitFillQuietMs = 2000ms）：退出腿 Filled 后立即进入终态，
     期间不把"腿已终态"误报为"腿缺失"，平仓瞬间也绝不发起任何新单。
  4. 消除 12-14 / 12-16 两次卡死的触发条件：平仓成交瞬间不再出现复用同一 OCO ID 的补腿单
     与 NT8 的 OCO 联动撤单并发。
  5. 其余逻辑不变：建仓创建两条腿（+TP1）、数量同步、Move to BE、TP1 自动保本、Flat All。

v13.8 相对 v13.7 的改动（Move to BE 时刷新止盈的期望价）：
  1. 缺陷：MoveStopToBreakeven 只设了 expectedStopPrice 就 ArmPriceGuard()，没刷新
     expectedTargetPrice。该值还停留在建仓时的初始止盈价；若用户手动改过止盈价，
     守护窗口（4 秒）内下一次 TP 订单事件（SL 改单的 ChangePending 快照等）会被
     RunPriceGuard 判为"不一致"，把止盈价改回开仓旧价（19:27:40 事故）。
  2. 修复：ArmPriceGuard 前用 FindOurLeg(targetOrderName, side) 的实盘 LimitPrice
     刷新 expectedTargetPrice（无活动腿时退回 managedTargetPrice），守护只保护止损改单、
     不再误伤手动修改的止盈价。
  3. 不改动其它逻辑：Move to BE 的止损目标价、数量、守卫护栏全部不变。

v13.9 相对 v13.8 的改动（面板信息增强：预计盈亏 / PnL / 选择器并排）：
  1. 仓位行去掉 "Avg" 显示，改为 "方向 手数  |  PnL: 金额"：PnL 为按立刻平仓价计算的浮动盈亏
     （Long 用 Bid / Short 用 Ask；空仓显示 $0；有持仓但行情未就绪显示 --）。
  2. 订单信息每行末尾追加"该腿全部成交时的预计盈亏"：SL 通常为负（红），TP/TP1 为正（绿）；
     金额 = 剩余手数 × (出场价-均价)/TickSize × 易手Tick价值，方向按当前持仓方向取符号。
  3. 金额格式统一带 $、正数不加 + 号、最多两位小数并去尾零（$100 / -$37.5 / $0）。
  4. 颜色：亏损=红、盈利=绿（用户明确指定，与红涨绿跌相反）；Tone 由符号决定。
  5. 数值随仓位/订单价格变化即时刷新（现有快照链路）；PnL 额外随 Bid/Ask 刷新，
     OnMarketDataUpdate 触发节流刷新（≤5 次/秒，仅持仓且面板已订阅时）。
  6. Account 与 Instrument 选择器改为同一排两列（长说明移入 ToolTip），节省一行高度。
  7. 不触碰任何订单逻辑：不新增 CreateOrder/Submit/Cancel/Change。

v13.10 相对 v13.9 的改动（订单信息四列对齐）：
  1. SL / TP / TP1 不再用 "A | B | C | D" 纯文本拼接（"SL"/"TP"/"TP1" 长度不同导致列错位），
     改为固定 4 列 Grid：名称(状态) | Qty | 价格 | 预计盈亏。
  2. 列宽 GridLength.Auto 按各行最宽内容自动确定：价格列与预计盈亏列右对齐，三行对齐成表。
  3. 预计盈亏仍在第 4 列单独上色（亏损红 / 盈利绿 / 中性默认色）；无活动腿时仍回退到原单行提示文本。
  4. 行/列控件在 BuildUi 时一次性创建（最多 3 行），每次快照只改 Text/Foreground/Visibility，
     不重复创建控件；BracketLegSnapshot 新增 Name / QtyText / PriceText 三个分列字段。
  5. 不触碰订单逻辑与快照数值口径。

v13.11 相对 v13.10 的改动（TP1 手数从主止盈中分出，消除券商敞口超限）：
  1. 背景：FundedNext Futures Flex $150K 的合约上限是 8 mini；Tradovate 按「敞口」计：
     |持仓 + 所有活动挂单的签名手数|，OCO 的 SL、TP 各算一张。6 手多单 + SL 6 + TP 6 +
     独立 TP1 3 算出来是 9 > 8 → TP1 被拒（Rule #5257），手动补 TP1 同样被拒。
  2. 建仓时若确实会提交 TP1（有价格、通过护栏、CreateOrder 成功），主 TP 数量改为
     plannedQuantity − tp1Quantity（6 手 → TP1 3 手 + 主 TP 3 手）。拆分后敞口 = |6−6−3−3| = 6。
     未提交 TP1、或下单 1 手（主 TP 会被减到 0）时维持原样：主 TP = 全部数量。
  3. SynchronizeOwnedBracketQuantity：主 TP 的期望剩余数量 = 持仓 − 活动 TP1 的剩余手数，
     止损仍 = 持仓。TP1 被拒 / 被撤 / 全部成交后该值为 0，主 TP 自动补回全部持仓。
     不能再用「TP = 持仓」：那会在建仓后第一拍就把主 TP 从 3 改回 6，等于撤销拆分。
  4. CancelTp1AfterPositionClosed：拆分后主 TP 全部成交剩下的仓位正好等于 TP1 手数、
     由 TP1 接手平掉，所以「TP 成交」不再撤销 TP1；改为只在止损腿 Filled（它恒等于持仓，
     成交即吃干净整个仓位）时才撤销 TP1。
  5. 其它逻辑不变：SL 数量同步、价格守护、TP1 自动保本、Move to BE、Flat All、TP1 只向下收敛。

v13.12 相对 v13.11 的改动（修 TP1 成交瞬间主 TP 被错误从 3 改回 6）：
  1. 缺陷（2026-12-31 00:13 实测）：TP1 的 Filled 事件先到（同一毫秒），此时 ReadPosition
     仍返回成交前的仓位 6，而 TP1 剩余已归零 → 公式「主 TP = 持仓 − TP1 剩余」算出 6，
     把刚分出 3 手的主 TP 又改回 6（日志：TP Qty 3->6 与 TP1 Filled 同毫秒）。
     随后正确快照 (Long 3) 到来时 TP 已 ChangePending → Working(Qty 6)，且 1.5 秒重试间隔
     内没有证据再改回；若价格先触 TP，会按 6 手卖出 3 手持仓 → 反手做空 3 手。
  2. 修复：新增 ExitFillQuantitySyncQuietMs = 1000。退出腿（SL/TP/TP1）进入 Filled 后的
     窗口内，SynchronizeOwnedBracketQuantity 只禁止把主 TP 的手数「调大」（调小照常，
     止损同步不受影响）。等持仓快照落地后公式回到 3 = 3，不产生任何改单。
  3. 其余逻辑不变：建仓拆分、TP1 被拒/被撤后主 TP 自动补回全量、TP 成交不撤 TP1 等。

v13.13 相对 v13.12 的改动（修 TP1 部分成交误加大主 TP + SL 数量停在 5 导致反手）：
  1. 缺陷（2026-12-31 00:44 实测，SellShort 6 手、TP1 3 手、主 TP 3 手、SL 6 手）：
     ① TP1 PartFilled(Filled=1) 时 lastExitFillUtc 未更新（只认 Filled）→ v13.12 静默护栏不生效；
        此刻 ReadPosition 还是旧仓位 6、TP1 剩余已变 2 → 主 TP 期望 = 6 − 2 = 4 → TP Qty 3->4。
     ② TP1 剩余成交（仓位 5→3）后，SL 需 5→3、TP 需 4→3，但两次修正请求都落在
        QuantitySyncRetryDelayMs（1500ms，距 33.832 那次改单仅 0.37~1.12 秒）内被跳过，
        之后到 42.900 都没有新事件再触发同步 → SL 停在 5 手、TP 停在 4 手。
     ③ SL(5 手) 触发只平掉 3 手持仓 → 反手 Long 2，程序按「方向反转」建了新的 Long 2 bracket。
  2. 修复 a：退出腿 PartFilled 也写入 lastExitFillUtc（缺失提示 2 秒静默窗 + 数量防误调 1 秒窗都生效）。
     自动保本仍只在 Filled 触发（TP1 必须完全成交才做 BE）。
  3. 修复 b：ShouldAttemptQuantitySync 中「往下调」（desired < 当前挂单数量）不等 1.5 秒重试间隔，
     立即提交 —— 调小是降低风险的收缩；调大仍受延迟与次数限制。
  4. 其余逻辑不变。版本号 v13.12 → v13.13；NT8.md 新增第 19 节。

v13 相对上一版的改动：
  1. 删除面板上的 AUTO ORDER SAFETY（开关 + Resume 按钮）。手数同步恒定开启。
  2. 新增 bracketIssuedForCurrentPosition 闸门：一个持仓周期只允许创建一次初始
     保护单，杜绝"减仓后被当成新周期、按均价重算止损"。
  3. 数量改单显式携带 StopPriceChanged / LimitPriceChanged（= 当前已确认价）。
  4. 新增价格守护与回退纠正。
  5. 去掉会卡死的全局熔断状态，改为纯限流 + 每单最多 3 次尝试。

---

_最后更新：2026-12-31，对应 v13.14（止损腿纳入静默窗；看门狗每秒兜底核对；清 pendingTp1Price；文件头 changelog 迁入附录）；新增第 20 节，第 6 节同步。_
