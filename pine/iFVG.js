//@version=6
indicator("iFVG 策略", shorttitle="iFVG 策略", format=format.price, precision=0, overlay=true, max_lines_count = 500, max_labels_count = 500, max_boxes_count = 500)
// Define "fp" as the number of periods and keep a minimum value of 1 for error handling.
fp = input.int(group = "Fractal", title="Fractal Periods", defval=1, minval=1)
fp_sweep_show = input.int(group = "Fractal", title="已清扫分型最多显示 N 个（只留最近被清扫的 N 个）", defval=10, minval=1, maxval=100)
fp_line_color = input.color(group = "Fractal", title="Fractal color", defval=color.black)
risk = input.int(group = "计算", title="Risk", defval=400, minval=1)
tick_price = input.float(group = "计算", title="tick_price", defval=0.5, minval=0.1, step=0.1)


// ------------ 大周期3K 分形（周期由输入「大分形周期」决定，须大于图表周期；红色水平线向右延伸，并决定小周期分形检测窗口的左边界）
// 图表运行在更小周期（如 15s），这里用 request.security 取「大分形周期」已收盘 K 线做 3K 分形判定：
//   上分型：中间那根大周期K 线高点同时高于左右相邻两根
//   下分型：中间那根大周期K 线低点同时低于左右相邻两根
// 只记住最近一个上分型点和一个下分型点：各画一条水平线向右延伸，并取两者中更靠左者作为小周期分形显示的左边界 A。
htf_tf = input.timeframe("15", "大分形周期", group = "大分形周期")
htf_line_color = input.color(color.red, "大周期上/下分型线颜色", group = "大分形周期")
htf_line_width = input.int(2, "大周期上/下分型线粗细", minval=1, maxval=10, group = "大分形周期")

// lookahead_on + 历史偏移 [1]/[2]/[3] 为非重绘写法：取到的始终是最近 3 根"已收盘"的大周期K 线
//   htf_h1/htf_l1 = N-1（最近一根已收盘 大周期）；htf_h2/htf_l2 = N-2（分形候选）；htf_h3/htf_l3 = N-3
//   htf_t2 = 分形候选那根 大周期K 线的开盘时间（用于去重与定位）
[htf_h1, htf_h2, htf_h3, htf_l1, htf_l2, htf_l3, htf_t2] = request.security(
  syminfo.tickerid, htf_tf,
  [high[1], high[2], high[3], low[1], low[2], low[3], time[2]],
  lookahead = barmerge.lookahead_on)

// 记录最近几个 大周期周期起点对应的图表 bar_index，把 大周期分形 K 线映射到 15s 图表横坐标
var int[] htf_start_times = array.new_int()
var int[] htf_start_bars = array.new_int()
if timeframe.change(htf_tf)
    array.push(htf_start_times, time(htf_tf))
    array.push(htf_start_bars, bar_index)
    if array.size(htf_start_times) > 5
        array.shift(htf_start_times)
        array.shift(htf_start_bars)

var line htf_up_line = na        // 最近一个 大周期上分型点：红线
var line htf_dn_line = na        // 最近一个 大周期下分型点：红线
var int htf_last_up_t = 0        // 上分型点所在 大周期K 线时间（去重）
var int htf_last_dn_t = 0        // 下分型点所在 大周期K 线时间（去重）
var int htf_up_bar = na          // 上分型点在图表上的 bar_index（分形所在 大周期K 线的第一根 15s K）
var int htf_dn_bar = na          // 下分型点在图表上的 bar_index
var float htf_up_px = na         // 上分型点价格（该 大周期K 的高点）
var float htf_dn_px = na         // 下分型点价格（该 大周期K 的低点）
var int fp_total = 0             // 全历史累计识别到的 15s 分型数（仅用于调试统计，不参与显示）

htf_is_up_fp = not na(htf_h2) and htf_h2 > htf_h1 and htf_h2 > htf_h3
htf_is_dn_fp = not na(htf_l2) and htf_l2 < htf_l1 and htf_l2 < htf_l3

htf_pos = array.indexof(htf_start_times, htf_t2)
int htf_fp_bar = na
if htf_pos >= 0
    htf_fp_bar := array.get(htf_start_bars, htf_pos)

if htf_is_up_fp and htf_t2 != htf_last_up_t and not na(htf_fp_bar)
    htf_last_up_t := htf_t2
    htf_up_bar := htf_fp_bar
    htf_up_px := htf_h2
    if not na(htf_up_line)
        line.delete(htf_up_line)
    htf_up_line := line.new(x1 = htf_fp_bar, y1 = htf_h2, x2 = bar_index, y2 = htf_h2, color = htf_line_color, width = htf_line_width)

if htf_is_dn_fp and htf_t2 != htf_last_dn_t and not na(htf_fp_bar)
    htf_last_dn_t := htf_t2
    htf_dn_bar := htf_fp_bar
    htf_dn_px := htf_l2
    if not na(htf_dn_line)
        line.delete(htf_dn_line)
    htf_dn_line := line.new(x1 = htf_fp_bar, y1 = htf_l2, x2 = bar_index, y2 = htf_l2, color = htf_line_color, width = htf_line_width)

// 与分形检测一致：每根新 K 线把线右端延伸到当前 bar
if not na(htf_up_line)
    line.set_x2(htf_up_line, bar_index)
if not na(htf_dn_line)
    line.set_x2(htf_dn_line, bar_index)

// 15s 分形检测窗口的左边界 A：
//   最近一个上分型点（htf_up_bar）与最近一个下分型点（htf_dn_bar）中更靠左（更早）的那个
//   两者都不存在时 na → 不过滤、全部展示（边界视为图表最开头）；只有一个时就用已存在的那个
int fp_window_start = na
if not na(htf_up_bar) and not na(htf_dn_bar)
    fp_window_start := htf_up_bar < htf_dn_bar ? htf_up_bar : htf_dn_bar
else if not na(htf_up_bar)
    fp_window_start := htf_up_bar
else if not na(htf_dn_bar)
    fp_window_start := htf_dn_bar

// 当前 bar 对应的 15s 分形点（bar_index - fp）是否落在窗口内（含边界 A 本身）
bool fp_in_window = na(fp_window_start) or (bar_index - fp) >= fp_window_start


// 变量
type GlobalVar
    float highFractal
    float lowFractal
    string lastSet

var G = GlobalVar.new(0,0,"")


// highFractal
bool highflagDownFrontier = true
bool highflagUpFrontier0 = true
bool highflagUpFrontier1 = true
bool highflagUpFrontier2 = true
bool highflagUpFrontier3 = true
bool highflagUpFrontier4 = true

for i = 1 to fp
    highflagDownFrontier := highflagDownFrontier and (high[fp-i] < high[fp])
    highflagUpFrontier0 := highflagUpFrontier0 and (high[fp+i] < high[fp])
    highflagUpFrontier1 := highflagUpFrontier1 and (high[fp+1] <= high[fp] and high[fp+i + 1] < high[fp])
    highflagUpFrontier2 := highflagUpFrontier2 and (high[fp+1] <= high[fp] and high[fp+2] <= high[fp] and high[fp+i + 2] < high[fp])
    highflagUpFrontier3 := highflagUpFrontier3 and (high[fp+1] <= high[fp] and high[fp+2] <= high[fp] and high[fp+3] <= high[fp] and high[fp+i + 3] < high[fp])
    highflagUpFrontier4 := highflagUpFrontier4 and (high[fp+1] <= high[fp] and high[fp+2] <= high[fp] and high[fp+3] <= high[fp] and high[fp+4] <= high[fp] and high[fp+i + 4] < high[fp])
flagUpFrontier = highflagUpFrontier0 or highflagUpFrontier1 or highflagUpFrontier2 or highflagUpFrontier3 or highflagUpFrontier4

highFractal = (highflagDownFrontier and flagUpFrontier)


// lowFractal
bool lowflagDownFrontier = true
bool lowflagUpFrontier0 = true
bool lowflagUpFrontier1 = true
bool lowflagUpFrontier2 = true
bool lowflagUpFrontier3 = true
bool lowflagUpFrontier4 = true

for i = 1 to fp
    lowflagDownFrontier := lowflagDownFrontier and (low[fp-i] > low[fp])
    lowflagUpFrontier0 := lowflagUpFrontier0 and (low[fp+i] > low[fp])
    lowflagUpFrontier1 := lowflagUpFrontier1 and (low[fp+1] >= low[fp] and low[fp+i + 1] > low[fp])
    lowflagUpFrontier2 := lowflagUpFrontier2 and (low[fp+1] >= low[fp] and low[fp+2] >= low[fp] and low[fp+i + 2] > low[fp])
    lowflagUpFrontier3 := lowflagUpFrontier3 and (low[fp+1] >= low[fp] and low[fp+2] >= low[fp] and low[fp+3] >= low[fp] and low[fp+i + 3] > low[fp])
    lowflagUpFrontier4 := lowflagUpFrontier4 and (low[fp+1] >= low[fp] and low[fp+2] >= low[fp] and low[fp+3] >= low[fp] and low[fp+4] >= low[fp] and low[fp+i + 4] > low[fp])
flagDownFrontier = lowflagUpFrontier0 or lowflagUpFrontier1 or lowflagUpFrontier2 or lowflagUpFrontier3 or lowflagUpFrontier4

lowFractal = (lowflagDownFrontier and flagDownFrontier)

type Fractal
    line line_fp
    label label_fp
    int bar_idx
    float price
    bool is_low
    bool is_sweep
    int sweep_bar_idx

var Fractal[] fp_list = array.new<Fractal>()

Fractal cur_fp = na

if lowFractal
    bar_idx = bar_index - fp
    fp_total += 1
    // 只记录窗口（大周期分型点 A 及右侧）内的分型；窗口左侧不创建图形、不入数组
    if fp_in_window
        price = low[fp]
        line_fp = line.new(x1 =bar_idx, y1 = price, x2 = bar_index, y2 = price, color = fp_line_color, width = 1)
        label_fp = label.new(
            x = bar_index, y = price, 
            xloc = xloc.bar_index, yloc = yloc.price, 
            text = str.tostring(price), 
            style = label.style_label_left, 
            textcolor = color.black, 
            color = color.new(color.white, 100)
        )
        cur_fp := Fractal.new(line_fp, label_fp, bar_idx, price, true)
        array.push(fp_list, cur_fp)
if highFractal
    bar_idx = bar_index - fp
    fp_total += 1
    if fp_in_window
        price = high[fp]
        line_fp = line.new(x1 =bar_idx, y1 = price, x2 = bar_index, y2 = price, color = fp_line_color, width = 1)
        label_fp = label.new(
            x = bar_index, y = price, 
            xloc = xloc.bar_index, yloc = yloc.price, 
            text = str.tostring(price), 
            style = label.style_label_left, 
            textcolor = color.black, 
            color = color.new(color.white, 100)
        )
        cur_fp := Fractal.new(line_fp, label_fp, bar_idx, price, false)
        array.push(fp_list, cur_fp)
    
// 统一维护：边界裁剪 → 延伸/清扫判定 → 自管数量上限
// 关键：任何时候脚本持有的 line/label 数量都必须低于 TradingView 的单脚本硬限（各 500）。
//       一旦超限，系统会自动回收最旧对象，脚本手里的旧句柄失效/被复用；
//       之后再对失效句柄调用 delete() 会误删其他对象（之前"分型有记录但线没了"就是这个原因）。
Fractal[] kept = array.new<Fractal>()
for f in fp_list
    if not na(fp_window_start) and f.bar_idx < fp_window_start
        // 窗口左边界 A 右移后，落在 A 左侧的旧分型从图表与记录中一并移除
        if not na(f.line_fp)
            line.delete(f.line_fp)
        if not na(f.label_fp)
            label.delete(f.label_fp)
    else
        if f.is_sweep
            // 已清扫：虚线只延伸到被清扫的那根 K 线（不是最新 K）
            f.line_fp.set_x2(f.sweep_bar_idx)
        else
            f.line_fp.set_x2(bar_index)
            if not na(f.label_fp)
                f.label_fp.set_x(bar_index)
            if f.price < math.max(high, high[1]) and f.price > math.min(low, low[1])
                f.is_sweep := true
                f.sweep_bar_idx := bar_index
                f.line_fp.set_style(line.style_dashed)
                label.delete(f.label_fp)
                f.label_fp := na          // 标签已删，置空避免再次删除（防句柄失效）
        kept.push(f)

// 已清扫分型：只保留"最近被清扫"的 fp_sweep_show 个（默认 10）—— 按清扫时间 sweep_bar_idx 排序，不按生成时间
Fractal[] sw_now = array.new<Fractal>()
for fc in kept
    if fc.is_sweep
        sw_now.push(fc)
if array.size(sw_now) > fp_sweep_show
    // 取第 fp_sweep_show 新的清扫 bar 作为门槛（ascending 排序后取倒数第 N 个）
    int[] sw_t = array.new_int()
    for fs in sw_now
        sw_t.push(fs.sweep_bar_idx)
    array.sort(sw_t, order.ascending)
    int cut_t = array.get(sw_t, array.size(sw_t) - fp_sweep_show)
    // 严格晚于门槛的必留；与门槛同一根 bar 被清扫的按生成先后补足剩余名额
    int newer_n = 0
    for fs in sw_now
        if fs.sweep_bar_idx > cut_t
            newer_n += 1
    int tie_left = fp_sweep_show - newer_n
    Fractal[] kept2 = array.new<Fractal>()
    for fd in kept
        bool keep_fd = true
        if fd.is_sweep
            if fd.sweep_bar_idx < cut_t
                keep_fd := false
            else if fd.sweep_bar_idx == cut_t
                if tie_left > 0
                    tie_left -= 1
                else
                    keep_fd := false
        if keep_fd
            kept2.push(fd)
        else
            if not na(fd.line_fp)
                line.delete(fd.line_fp)
            if not na(fd.label_fp)
                label.delete(fd.label_fp)
    kept := kept2
fp_list := kept

// （原 fp_keep_max 自管上限已按要求移除：窗口内能画多少画多少，上限由 TradingView 硬限 500 条线兜底）

plotshape(lowFractal and fp_in_window, style=shape.triangleup, location=location.belowbar, offset=-fp, color=color.white)
plotshape(highFractal and fp_in_window, style=shape.triangledown, location=location.abovebar, offset=-fp, color=color.black)

if lowFractal
    if G.lastSet != "down" or low[fp] < G.lowFractal
        G.lowFractal := low[fp]
        G.lastSet := "down"
if highFractal
    if G.lastSet != "up" or high[fp] > G.highFractal
        G.highFractal := high[fp]
        G.lastSet := "up"

diffUpRT = math.abs(close - math.max(high, G.highFractal))
diffDownRT = math.abs(close - math.min(low, G.lowFractal))
countUpRT = math.round(risk / (diffUpRT / syminfo.mintick * tick_price))
countDownRT = math.round(risk / (diffDownRT / syminfo.mintick * tick_price))

// var line line_RT = na
// var label label_up_RT = na
// var label label_down_RT = na

// if not na(line_RT)
//     line.delete(line_RT)
// if not na(label_up_RT)
//     label.delete(label_up_RT)
// if not na(label_down_RT)
//     label.delete(label_down_RT)

// 创建线段（不延伸）
// line_RT := line.new(x1 = bar_index, y1 = close, x2 = bar_index + 5, y2 = close, color = color.black, width = 2)
// 格式化价格显示（使用平台默认的价格格式）
// label_down_RT := label.new(x = bar_index + 5, y = close, xloc = xloc.bar_index, yloc = yloc.price, text = str.tostring(countDownRT), style = label.style_label_upper_right, textcolor = color.black, color = color.new(color.white, 100))
// label_up_RT := label.new(x = bar_index + 5, y = close, xloc = xloc.bar_index, yloc = yloc.price, text = str.tostring(countUpRT), style = label.style_label_lower_right, textcolor = color.black, color = color.new(color.white, 100))



// ------------------ FVG
fvg_max = input.int(4, "显示最后 N 个 FVG", minval=1, group = "FVG")
fvg_bull_color = input.color(color.new(color.green, 80), "Bullish FVG color", group = "FVG")
fvg_bear_color = input.color(color.new(color.red, 80), "Bearish FVG color", group = "FVG")
ifvg_color = input.color(color.new(color.blue, 80), "iFVG color", group = "FVG")
fvg_small_color = input.color(color.new(color.yellow, 80), "Small FVG color", group = "FVG")
fvg_min_ticks = input.int(4, "FVG min ticks", minval = 1, group = "FVG")

type FVG
    box fvg_box
    label label_size
    int bar_idx
    bool is_bull
    bool is_ifvg
    bool is_too_small
    float SL

var FVG[] fvgs = array.new<FVG>()
var normal_fvg_count = 0

if bar_index >= 2
    // Bullish FVG 检测（向上跳空不重叠）
    is_bull_fvg = low > high[2] and low >= high[2]
    // Bearish FVG 检测（向下跳空不重叠）
    is_bear_fvg = high < low[2] and high <= low[2]

    if is_bull_fvg or is_bear_fvg
        // 计算 box 的上下边界（注意：top >= bot）
        var float top = na
        var float bot = na
        var color bgc = na
        var bool to_samll = false
        if is_bull_fvg
            // gap between high[2] (bot) and low (top)
            bot := high[2]
            top := low
            bgc := fvg_bull_color
        else
            // bearish: gap between low[2] (top) and high (bot)
            top := low[2]
            bot := high
            bgc := fvg_bear_color

        to_samll := math.abs(top - bot) < syminfo.mintick * fvg_min_ticks 
        if to_samll
            bgc := fvg_small_color

        // Create box: span from the left candle (bar_index - 2) to current bar (bar_index)
        b = box.new(
            left = bar_index - 2, top = top, 
            right = bar_index, bottom = bot, 
            xloc = xloc.bar_index, border_color = bgc, bgcolor = bgc
        )
        // 保存 metadata 到数组
        fvg = FVG.new(b, na, bar_index - 2, is_bull_fvg or (not is_bear_fvg), false, to_samll, is_bull_fvg ? high : low)   // 末位 SL 初值：形成那根 K 的高/低点
        array.push(fvgs, fvg)
        if not to_samll
            normal_fvg_count += 1

        // 如果数组长度超出 N，则删除最早的
        while normal_fvg_count > fvg_max
            // 删除最老的 box
            old_fvg = array.shift(fvgs)
            // 删除画布上的对象
            if not na(old_fvg)
                if not na( old_fvg.fvg_box)
                    box.delete(old_fvg.fvg_box)
                if not na( old_fvg.label_size)
                    label.delete(old_fvg.label_size)
                if not old_fvg.is_too_small
                    normal_fvg_count -= 1

var line line_BE = na

for [idx, fvg] in fvgs
    if fvg.is_ifvg
        continue
    // 性能优化：SL 改为在 FVG 对象上增量维护（每根 K O(1)），替代原来对每个 FVG 每根 K 调用一次"动态长度"的 ta.highest / ta.lowest。
    // 原写法 ta.highest(bar_index - fvg.bar_idx - 1) 等价于"自 FVG 形成那根 K 起至当前 K 的最高价"，ta.lowest 同理取最低价；
    // 这里对多头顶  math.max(SL, high)、空头顶 math.min(SL, low)，价格序列完全一致。
    fvg.SL := fvg.is_bull ? math.max(fvg.SL, high) : math.min(fvg.SL, low)
    if fvg.is_bull
        if close <= fvg.fvg_box.get_bottom()
            fvg.fvg_box.set_right(bar_index)
            if not fvg.is_too_small
                fvg.fvg_box.set_bgcolor(ifvg_color)
                fvg.fvg_box.set_border_color(ifvg_color)
                fvg.label_size := label.new(
                    x = fvg.bar_idx + 1, y = fvg.fvg_box.get_bottom(), 
                    style = label.style_label_center, color = color.new(color.white, 100), 
                    textcolor = color.black,
                    text = str.tostring(math.abs(fvg.fvg_box.get_top() - fvg.fvg_box.get_bottom()))
                )
            fvg.is_ifvg := true
            price_BE = close - (fvg.SL - close) * 0.2
            if not na(line_BE)
                line.delete(line_BE)
            line_BE := line.new(
                x1 = fvg.bar_idx, y1 = price_BE,
                x2 = bar_index, y2 = price_BE,
                color = color.yellow, width = 2, style = line.style_dotted
            )
    else 
        if close >= fvg.fvg_box.get_top()
            fvg.fvg_box.set_right(bar_index)
            if not fvg.is_too_small
                fvg.fvg_box.set_bgcolor(ifvg_color)
                fvg.fvg_box.set_border_color(ifvg_color)
                fvg.label_size := label.new(
                    x = fvg.bar_idx + 1, y = fvg.fvg_box.get_top(), 
                    style = label.style_label_center, color = color.new(color.white, 100), 
                    textcolor = color.white,
                    text = str.tostring(math.abs(fvg.fvg_box.get_top() - fvg.fvg_box.get_bottom()))
                )
            fvg.is_ifvg := true
            price_BE = close + (close - fvg.SL) * 0.2
            if not na(line_BE)
                line.delete(line_BE)
            line_BE := line.new(
                x1 = fvg.bar_idx, y1 = price_BE,
                x2 = bar_index, y2 = price_BE,
                color = color.yellow, width = 2, style = line.style_dashed
            )
    float diff = 0.00
    if fvg.is_bull
        diff := math.abs(fvg.fvg_box.get_bottom() - fvg.SL)
        // diff := math.abs(fvg.fvg_box.get_bottom() - math.max(high, G.highFractal))
    else
        diff := math.abs(fvg.fvg_box.get_top() - fvg.SL)
        // diff := math.abs(fvg.fvg_box.get_top() - math.min(low, G.lowFractal))
    count = math.floor(risk / (diff / syminfo.mintick * tick_price))
    fvg.fvg_box.set_text(str.tostring(count))
    fvg.fvg_box.set_right(fvg.is_ifvg ? bar_index : bar_index + 1)

if not na(line_BE)
    line_BE.set_x2(bar_index)

// ------------ line_wick
check_wick_color1 = input.color(color.yellow, "Check wick color 1", group = "Check")
check_wick_color2 = input.color(color.red, "Check wick color 2", group = "Check")
check_wick_color_width = input.int(4, "Check wick color width", group = "Check")

var line line_wick = na
if not na(line_wick)
    line.delete(line_wick)

if close[1] > open[1] // up
    if high[1] - close[1] >= close[1] - low[1]
        line_wick := line.new(
            x1 = bar_index-1, y1 = close[1], 
            x2 = bar_index-1, y2 = high[1], 
            color = check_wick_color2, 
            width = check_wick_color_width
        )
    else if high[1] - close[1] >= close[1] - open[1]
        line_wick := line.new(
            x1 = bar_index-1, y1 = close[1], 
            x2 = bar_index-1, y2 = high[1], 
            color = check_wick_color1, 
            width = check_wick_color_width
        )
else if close[1] < open[1] // down
    if close[1] - low[1] >= high[1] - close[1]
        line_wick := line.new(
            x1 = bar_index-1, y1 = close[1], 
            x2 = bar_index-1, y2 = low[1], 
            color = check_wick_color2, 
            width = check_wick_color_width
        )
    else if close[1] - low[1] >= open[1] - close[1]
        line_wick := line.new(
            x1 = bar_index-1, y1 = close[1], 
            x2 = bar_index-1, y2 = low[1], 
            color = check_wick_color1, 
            width = check_wick_color_width
        )

// ------------- NY open
is930 = request.security(
    syminfo.tickerid,
    timeframe.period,
    hour(time, "America/New_York") == 9 and
    minute(time, "America/New_York") == 30 and
    second(time, "America/New_York") == 0
)

// 记录最近一次发生的位置
var int last930Index = na
// var bool last930Up = false
var line last930Line1 = na
var line last930Line2 = na
if is930
    last930Index := bar_index
    // last930Up := close >= open
    if not na(last930Line1)
        line.delete(last930Line1)
    if not na(last930Line2)
        line.delete(last930Line2)
    last930Line1 := line.new(
        x1 = bar_index,
        y1 = low - syminfo.mintick * 5,
        x2 = bar_index,
        y2 = low - syminfo.mintick * 6,
        extend = extend.right,
        color = color.red,
        width = 1
    )
    last930Line2 := line.new(
        x1 = bar_index,
        y1 = high + syminfo.mintick * 5,
        x2 = bar_index,
        y2 = high + syminfo.mintick * 6,
        extend = extend.right,
        color = color.red,
        width = 1
    )

// plotshape(
//     bar_index == last930Index and not last930Up, 
//     style=shape.labeldown, 
//     location=location.abovebar, 
//     color=color.new(color.white,65), 
//     textcolor=color.black,
//     text="9:30"
// )
// plotshape(
//     bar_index == last930Index and last930Up,
//     style=shape.labelup, 
//     location=location.belowbar, 
//     color=color.new(color.white,65), 
//     textcolor=color.black,
//     text="9:30"
// )

// ------------ 调试表（确认脚本版本与分型窗口状态；旧版脚本没有这张表）
dbg_show = input.bool(true, "显示分型窗口调试表（版本自检）", group = "调试")
var table dbg_tbl = table.new(position.top_right, 1, 6, bgcolor = color.new(color.white, 15), frame_width = 1, frame_color = color.gray)
if dbg_show and barstate.islast
    color tc = color.black
    sz = size.small
    string up_txt = na(htf_last_up_t) or htf_last_up_t == 0 ? "-" : str.format_time(htf_last_up_t, "HH:mm:ss", "America/New_York") + " @ " + str.tostring(htf_up_px, format.mintick)
    string dn_txt = na(htf_last_dn_t) or htf_last_dn_t == 0 ? "-" : str.format_time(htf_last_dn_t, "HH:mm:ss", "America/New_York") + " @ " + str.tostring(htf_dn_px, format.mintick)
    string win_txt = "无（不过滤，全部展示）"
    if not na(fp_window_start)
        int wt = fp_window_start == htf_up_bar ? htf_last_up_t : htf_last_dn_t
        win_txt := str.format_time(wt, "HH:mm:ss", "America/New_York") + "  (bar_index " + str.tostring(fp_window_start) + ")"
    int dd_sweep = 0
    for dd in fp_list
        if dd.is_sweep
            dd_sweep += 1
    int dd_unsweep = array.size(fp_list) - dd_sweep
    table.cell(dbg_tbl, 0, 0, "iFVG 分型窗口调试（大分形周期版）", text_color = tc, text_size = sz)
    table.cell(dbg_tbl, 0, 1, "大周期上分型: " + up_txt, text_color = tc, text_size = sz)
    table.cell(dbg_tbl, 0, 2, "大周期下分型: " + dn_txt, text_color = tc, text_size = sz)
    table.cell(dbg_tbl, 0, 3, "记录起点 A: " + win_txt, text_color = tc, text_size = sz)
    table.cell(dbg_tbl, 0, 4, "窗口内 15s 分型: 未清扫 " + str.tostring(dd_unsweep) + " / 已清扫 " + str.tostring(dd_sweep), text_color = tc, text_size = sz)
    table.cell(dbg_tbl, 0, 5, "全历史累计识别(仅计数): " + str.tostring(fp_total), text_color = tc, text_size = sz)
