# iFVG.pine / iFVG.js 开发与排障记录

> 适用对象：接手维护 `CodesForTrading/pine/iFVG.js` 的后续 Agent / 开发者。
> 这是 **TradingView Pine Script v6** 指标（原名 `iFVG.pine`，为便于工作区预览改后缀 `.js`，内容仍是 Pine 代码，**不要用 JS 工具执行**）。
> 运行环境：用户的 TradingView 图表为 **15s 级别**（MNQ），脚本内通过 `request.security` 取更大周期做 3K 分形判定。
> 工作流：**只改本仓库文件** → 用户手动粘贴到 TradingView Pine Editor → 保存 → "更新到图表"。本仓库与 NinjaTrader 8 目录无关，**任何情况下不要去写 `NinjaTrader 8` 目录**。

---

## 1. 当前版本行为（截至 commit `bfbbdab`，429 行）

### 1.1 大周期 3K 分形（文件顶部，约 L11–L75）
- 输入（分组 `大分形周期`）：
  - `htf_tf = input.timeframe("15", "大分形周期")` —— **不限定 15m**，可设任意大于图表周期的周期（如 5 分钟图设 `60` 即 1 小时）。
  - `htf_line_color = input.color(color.red, ...)`、`htf_line_width = input.int(2, 1..10, ...)` —— 两条大周期分型线的颜色与粗细。
- 取数：`request.security(syminfo.tickerid, htf_tf, [high[1], high[2], high[3], low[1], low[2], low[3], time[2]], lookahead = barmerge.lookahead_on)`
  - 这是非重绘写法（`lookahead_on` + 历史偏移 `[1..3]`），始终只读 **已收盘** 的大周期 K 线：`htf_h1/htf_l1` = N-1、`htf_h2/htf_l2` = N-2（分形候选）、`htf_h3/htf_l3` = N-3、`htf_t2` = 候选 K 线开盘时间。
- 3K 分形（严格不等）：上分型 `h2 > h1 and h2 > h3`；下分型 `l2 < l1 and l2 < l3`。
- **只记住最近一个上分型点 + 最近一个下分型点**：各画 1 条水平线（`htf_up_line` / `htf_dn_line`），左端在分形所在大周期 K 线的开盘位置，右端延伸规则：**未清扫**时每根新 K 用 `set_x2(bar_index)` 延伸；**被清扫**后线右端固定在清扫那根 K（`htf_up_sweep_bar`/`htf_dn_sweep_bar`）不再延伸；新分型出现时删旧画新并重置清扫状态。清扫判定：上分型线 → 后续某根 15s K 的 `high > htf_up_px`；下分型线 → 后续某根 15s K 的 `low < htf_dn_px`（均严格不等）。调试表第 1/2 行末尾显示 `[未清扫]` / `[已清扫 HH:mm:ss]`。
- 变量：`htf_up_bar` / `htf_dn_bar` = 该 15m K 在图表上的 `bar_index`（缓冲区 `htf_start_times` / `htf_start_bars` 记录最近 5 个周期起点的 `time(htf_tf)` → `bar_index` 映射，用于定位；`array.indexof(htf_start_times, htf_t2)` 查找）。

### 1.2 图表周期 3K 分形（15s 分形）与"窗口"
- 判定沿用原 iFVG：`fp` 输入（默认 1 → 3 根 K）；右侧带 plateau 容差（`highflagUpFrontier1..4` / `lowflagUpFrontier*`：相邻 K 的高/低**相等**时，标记落在相等两根中**靠右/后**的那根；空头/多头左右邻严格比较）。
- **窗口左边界 A**（`fp_window_start`）：取 `htf_up_bar` 与 `htf_dn_bar` 中**更小（更早）**的那个；两者都无 → `na`（不过滤）；只有一个 → 用它。
- 15s 分型仅当 `bar_index - fp >= fp_window_start` 时才创建并展示（含 A 本身）；A 左侧：不建 line/label、不入数组、`plotshape` 不画；A 右移后旧的左侧分型会被 `line.delete`/`label.delete` 并移出数组。
- 展示形态：
  - `plotshape`：低分型白色上三角（下方）、高分型黑色下三角（上方）。
  - 未清扫：实线（`fp_line_color` 默认黑，宽 1）+ 右侧价格数字标签（`label.style_label_left`）；每根新 K 延伸。
  - 已清扫（后续 K 的 `max(high, high[1]) > price > min(low, low[1])`）：线改 `line.style_dashed`、删除标签（并 `label_fp := na`），**虚线只延伸到 `sweep_bar_idx`（被清扫那根 K），不再随最新 K 延伸**。
  - 已清扫分型只保留**最近被清扫的 N 个**（`sweep_bar_idx` 最新，输入 `fp_sweep_show`，默认 **10**）；超出时从最旧被清扫的开始删线并移除；同一根 K 并列被清扫的按生成先后补足名额。
- 数组：`fp_list`（单一数组，按时间序，含清扫状态字段 `is_sweep`/`sweep_bar_idx`）；旧的未清扫/已清扫双数组已废弃。
- 数量：**不设总条数自管上限**（`fp_keep_max` 已按要求移除，commit `5c12989`）；能画多少画多少，靠 `indicator()` 的 500 上限兜底。
- 其他既有模块未动：`G` 极值跟踪（喂给已注释的 RT 计数，无图形）、FVG/iFVG 箱体与定仓数字、`line_BE`、影线检查、9:30 NY 开盘线。

### 1.3 调试表（版本自检，文件末尾）
- 输入 `显示分型窗口调试表（版本自检）`（默认 true），图表右上角 `table` 6 行：大周期上/下分型时间与价格、记录起点 A（时间 + bar_index）、窗口内 15s 分型数（未清扫/已清扫）、全历史累计识别数（仅计数 `fp_total`）。
- 用途：**确认图上跑的是哪一版代码**（旧版没有这张表）+ 核对 A 与窗口内数量。曾借此定位"记录正常但线不显示"的根因。

---

## 2. 遇到的问题与根因（时间顺序）

| # | 现象 | 根因 | 处理 |
|---|---|---|---|
| 1 | 9:38 这根 K 的"分型点"没显示 | 不是 bug：该 K 是 inside bar —— 高点低于左右邻、低点高于左邻，不满足 3K 分型（严格不等） | 无需改代码；另说明 plateau 规则（相等时标在靠右那根） |
| 2 | 以为"线只从 10:12:45 才开始 = 旧版 20/10 上限还在" | **误判**。先是量测截图发现线只到 ~30 条，误归因于旧版 20/10 上限没被替换；后加调试表证明新版已生效（窗口内记录 141 个） | 继续排查 |
| 3 | 调试表显示记录 141 个，但图上无对应线段；用户测到"图上只有约 30 条线" | **真根因：TradingView 绘图对象上限**。`line/label/box` 每类最多 500 个，上限由 `indicator(..., max_lines_count / max_labels_count / max_boxes_count)` 声明；**不声明时默认仅约 50 个**；超限**不报错**，运行时 GC 自动删除**最旧**对象。本脚本最早 `indicator()` 从未声明这几个参数 → 实际只显示约 50 条线（再扣掉 15m 红线 2、wick 1、BE 1、9:30 线 2 ≈ 6 条 → 分型线只剩 ~44 条），与"只有 30 个左右"吻合 | `a8d03f2`：`indicator(..., max_lines_count = 500, max_labels_count = 500, max_boxes_count = 500)` |
| 4 | （更正）曾把 #3 解释为"历史阶段创建 9453 条线超限 → 句柄失效/复用 → 剪枝批量 delete 误删保留线" | **该解释只是推测，无官方依据，非主因**（官方机制就是 GC 删最旧）。代码里保留的防御措施（删 label 后置 `na`、只删仍持有的对象、统一 `fp_list`）无副作用，可继续保留 | 文档标注更正 |
| 5 | 已清扫的虚线本该止于清扫那根 K，却延伸到了最新 K | 合并数组 `ba67b37` 时循环里对所有分型都执行 `set_x2(bar_index)` | `64a6f03`：`is_sweep` 分支改为 `set_x2(sweep_bar_idx)`；仅未清扫分支延伸 |
| 6 | "最近 10 个已清扫"按生成时间排序了 | 需求是"最近**被清扫**"：一个很早生成、很晚被清扫的分型也算最近 | `b4380d1`：取所有已清扫 `sweep_bar_idx` 升序排序，第 N 新的作门槛 `cut_t`；`< cut_t` 删线移除、`> cut_t` 必留、`== cut_t` 并列按生成先后补足名额 |
| 7 | 自管上限 `fp_keep_max=320` 多余 | 用户要求"能绘制多少就多少"（正常窗口内不会上百条） | `5c12989`：删输入及裁剪 `while` |
| 8 | `m15_tf` 命名/默认绑死 15m | 大周期应为可配输入（5m 图可配 1h） | `5c12989`：`htf_tf`，标题/分组"大分形周期"；全部 `m15_` → `htf_`；两红线颜色/粗细改为输入 |
| 9 | 图上出现红绿 5×5 方块等非本脚本产物 | 仓库代码只画 `shape.triangleup`(白) / `shape.triangledown`(黑) 小三角 + 水平线；方块等是**别的叠加指标**（口径不同，如 9:38 处方块点并非 3K 分型）。注：9:30 处的红色竖线**是本脚本的**（见下一条），此前误判为别的指标产物 | 只是观测说明，不影响本脚本 |
| 10 | 9:30 上下两条红竖线：低点那条次日不被删除（line 泄漏） | 原代码两次 `line.new` 都赋给 `last930Line1`，第一条（低点线）引用丢失。**用户原意**：在 9:30 K 线上下各画一条红色竖线；用户已自行修正：第二条改为 `last930Line2 := line.new(...)` | `3d358eb`（用户提交）：两条线各存 `last930Line1/2`，次日 9:30 一起删除，无泄漏 |
| 11 | FVG 反转块性能：每个 FVG 每根 K 调一次"动态长度"`ta.highest/lowest`（`ta.highest(bar_index - fvg.bar_idx - 1)`），且每根 K 遍历全部 FVG（含 small）重算并 `set_text/set_right` | 循环内动态长度 ta 调用开销大、写法不规范 | `bb2ec62`：`FVG.SL` 改为对象上**增量维护**（形成那根 K 初始化 `high`/`low`，之后多头顶 `math.max(SL, high)`、空头顶 `math.min(SL, low)`），与原"自 FVG 形成 K 起至当前 K 的极值"完全等价；已无 `ta.highest/ta.lowest` 调用 |
| 12 | 代码重复：15s 分型建对象 low/high 两段重复、删 line+label 3 处重复、plateau 3K 判定 high/low 两段对称展开 | 维护成本高、易漏改 | `4b94582`：`f_is_3k_fp(s)`（low 传 `-low` 复用 high 比较，等价性证明见文件注释）、`f_new_fp(list,is_low,center_bar,fp_price)`、`f_drop_fp_label(item)`/`f_drop_fp_objects(item)`；净 -15 行 |
| 13 | 去重第二批：wick 检查 4 个 `line.new` 分支、FVG 反转 bull/bear 两块、9:30 两条竖线、G 极值跟踪 low/high 两段 | 重复模式多、维护易漏 | `f91a8fc`：wick 合并为"算 `wick_col`/`wick_end` 后统一 `line.new`"；FVG 反转合并为单段（`inverted`/`edge`/`price_BE`/`style` 三元，bull=dotted、bear=dashed，textcolor 黑/白）；9:30 两线合并为 `f_930_line(y_a,y_b)`（x 固定 9:30 K、相差 1 tick + extend.right）；G 跟踪合并为 `f_update_extreme(g,dir,val)`；净 -35 行 |
| 14 | 健壮性与清理（用户批准，**不含 9:30 改水平线**——用户明确"不是水平线，别动"） | ① 9:30 判定用同周期 `request.security` 冗余；② `htf_tf` 若 ≤ 图表周期无提示静默失效；③ `diff==0` 时 FVG 框显示 NaN；④ 冗余条件/死代码/未用字段；⑤ 命名与 `var` in if | `3b47cb6`：`is930` 改 `hour/minute/second(time,"America/New_York")` 直接判断；新增 `if timeframe.in_seconds(htf_tf) <= timeframe.in_seconds(): runtime.error(...)`；`count = diff>0 ? ... : na`、`text = na(count) ? "-" : ...`；删 `GlobalVar/G/f_update_extreme/diffUpRT..countDownRT`、RT 注释块、9:30 注释 plotshape、`last930Index/last930Up`、`Fractal.is_low`、未用 `idx`；`is_bull_fvg=low>high[2]`、`is_bear_fvg=high<low[2]`、`FVG.new(..., is_bull_fvg, ...)`、去 if 内 `var`；`to_samll→is_small`、`b→boxObj`、`bgc→boxColor`、字段 `is_too_small→is_small`。文件 499→412 行 |

> 历史提交（仓库 `CodesForTrading`）：
> `0eab73d` 新增 iFVG.pine → `c71eecf` 15m 3K 分形红线（非重绘）→ `88479cc` 改名 iFVG.js → `2a8e878` 15s 分形限定窗口 A、删 20/10 上限 → `ffa051f` 调试表 → `ba67b37` 统一 `fp_list` → `6cd0708` 清扫上限 10 → `b4380d1` 按清扫时间 → `64a6f03` 虚线止于清扫 K → `a8d03f2` `indicator` 加 500 上限 → `5c12989` 去 `fp_keep_max`/改名/线样式输入 → `7c96a26` README → `3d358eb` 用户修正 9:30 双线 → `bb2ec62` FVG SL 增量维护（性能）→ `4b94582` 去重重构（3K 判定/建对象/删对象 helper）→ `f91a8fc` 去重第二批（wick/FVG 反转/9:30/G）→ `3b47cb6` 健壮性与清理（校验/去死代码/命名）→ `bfbbdab` 大周期分型线被清扫后止于清扫 K。

---

## 3. 查询/依据的文档

- **Lines and boxes（对象上限、GC、max_*_count）** — TradingView Pine 官方文档
  <https://www.tradingview.com/pine-script-docs/visuals/lines-and-boxes/>
  要点：单脚本最多 **500 lines / 500 boxes / 100 polylines**；由 `indicator()/strategy()` 的 `max_lines_count / max_boxes_count / max_polylines_count` 控制，**不指定默认约 50**；超限时运行时以 *garbage collection* 自动删除最旧的绘图对象（不报错）。`xloc.bar_index` 允许的最大 x 为 `bar_index + 500`。
- **Text and shapes（label 上限）** — 官方文档
  <https://www.tradingview.com/pine-script-docs/visuals/text-and-shapes/>
  要点：`label.new()` 最多显示 500 个 labels（`max_labels_count`，默认约 50）；同样用 GC 删最旧、只保留最近 drawn 的 labels。
- **中文镜像（Lines and boxes）** <https://pine-script-docs-zh.netlify.app/pine-script-docs/concepts/lines-and-boxes>（内容同上：500/500/100、默认 ~50、GC）。
- **v5 旧版文档（同规则）** <https://www.tradingview.com/pine-script-docs/en/v5/concepts/Lines_and_boxes.html>
- **`timeframe.change()` 参考** <https://docs.algo-trade-analytics.com/pinescript/reference/functions/timeframe-change> 与
  **Times, dates, and sessions（FAQ）** <https://id.tradingview.com/pine-script-docs/faq/times-dates-and-sessions>
  要点：`timeframe.change(tf)` → `series bool`，在指定周期新周期的第一根 bar 为 true（首根图表 bar 也算）；传入的周期须 ≥ 图表周期。本脚本用它记录大周期起点 → `bar_index` 映射缓冲（保留最近 5 个）。
- **非重绘 `request.security` 惯例**（`lookahead_on` + 历史偏移 `[1]`）：Pine 社区通用写法/官方 Repainting 概念页 <https://www.tradingview.com/pine-script-docs/concepts/repainting/>。
  用于本脚本：`[high[1], high[2], high[3], low[1], low[2], low[3], time[2]]` + `lookahead_on` → 永远只取最近 3 根已收盘大周期 K。
- **`indicator()` 声明** — 官方参考 <https://www.tradingview.com/pine-script-docs/reference/indicator/>（`max_lines_count` / `max_labels_count` / `max_boxes_count` 参数，最大 500）。

---

## 4. 排查经验 / 坑位清单（给后来者）

1. **任何 Pine 指标只要画 `line/label/box`，务必在 `indicator()` 里显式声明 `max_lines_count = 500`（及 label/box 同理）**；否则默认 ~50，超限后**静默删最旧**，表现像"记录还在、线莫名消失""只显示最近几十条"。
2. `plotshape`（本脚本的分型三角）**不占** line/label/box 对象池（属于 plot 绘图计数，每脚本 64 上限），所以会出现"三角都在、线没了"的错位现象。
3. 不要对可能已被 GC 回收/已删除的绘图句柄再次调用 `delete/set_*`（本脚本做法：删 label 后立即 `label_fp := na`；统一维护循环里只对数组内持有的对象操作）。
4. 调试表（右上角）是**版本自检**的唯一可靠手段：旧版无此表；表内 `记录起点 A` 应等于 `min(htf_up_bar, htf_dn_bar)` 对应时间；`窗口内` 数量应等于"大周期最近两个分型点之间 + 右侧"的全部 15s 3K 分型数。
5. 3K 分形是严格的（`>` / `<`）；等值 plateau 用原 iFVG 的 upFrontier 容差规则；不要把它和市面上"Pivot High/Low"类指标（口径不同、可能是别的叠加指标的红绿方块）混为一谈。
6. 改完必须提示用户：**粘贴 → 保存 → 看 Console 无报错 → 点"更新到图表"**；TV 上若有旧实例/多实例，图表行为可能像是"没生效"。
7. 向用户交付只给两件事：仓库文件路径（`CodesForTrading/pine/iFVG.js`）+ 行数/关键版本特征；不要替用户操作 TradingView。

## 5. 当前输入项清单（`bfbbdab`）

| 分组 | 输入 | 默认 | 说明 |
|---|---|---|---|
| Fractal | `Fractal Periods` (`fp`) | 1 | 3K 分形（fp=1） |
| Fractal | `已清扫分型最多显示 N 个` (`fp_sweep_show`) | 10 | 按清扫时间保留最近的 N 条虚线 |
| Fractal | `Fractal color` (`fp_line_color`) | black | 15s 分型线颜色/宽 1 |
| 计算 | `Risk` / `tick_price` | 400 / 0.5 | FVG 定仓数字（MNQ：$0.5/tick, 0.25 点） |
| 大分形周期 | `大分形周期` (`htf_tf`) | 15 | 可设任意 > 图表周期的 TF |
| 大分形周期 | 大周期上/下分型线颜色 / 粗细 | 红 / 2 | 两红线样式 |
| 调试 | `显示分型窗口调试表（版本自检）` | true | 右上角调试表 |
| FVG / Check | 原 iFVG 参数（fvg_max=4 等）未改 | — | — |

> 注：已移除 `fractal_max`、`sweep_fractal_max`（原 20/10 名额）以及 `fp_keep_max`（320 自管上限）。
