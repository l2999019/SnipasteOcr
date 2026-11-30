using System.Drawing.Drawing2D;
using System.Numerics;
using SnipasteOcr.Native;
using Sdcb.SimdPaddleOCR;

namespace SnipasteOcr;

/// <summary>
/// OCR 结果窗口: 原图 + 识别框叠加显示, 单击选词 / Shift 多选,
/// Ctrl+C 复制选中文字, 支持缩放与全选/全量复制/保存
/// </summary>
public sealed class OcrResultForm : Form
{
    private readonly Bitmap _src;
    private float _scale = 1f;
    private float _minScale;
    private PaddleOcrLine[] _lines = [];
    private readonly HashSet<int> _selected = [];
    private int _hover = -1;
    private CancellationTokenSource? _cts;
    // 订阅全局 OCR 引擎的状态事件用的处理器, 关窗时必须退订 (引擎是常驻单例)
    private Action<string>? _onEngineStatus;
    private bool _ocrDone;
    private bool _draggingMove; // 按住空白处拖动移动窗口
    private Point _dragStartScreen; // 按下时的鼠标屏幕坐标
    private Point _dragStartLoc;    // 按下时的窗口位置

    // ===== 字符级拖选 =====
    private bool _charDrag;                              // 正在文本块内拖选
    private bool _charDragMoved;                         // 拖选是否已移动
    private int _dragLine = -1;                          // 拖选所在行
    private int _dragAnchorChar;                         // 拖选起点字符索引
    private Point _dragAnchorClient;                     // 拖选起点 (客户端坐标)
    private (int Line, int Start, int End)? _partial;    // 行内选中范围 [Start, End)
    private float[][] _lineCumW = [];                    // 每行字符累计宽度权重
    // 拖选时离检测框左右边缘多近就算"贴到行首/行尾" (屏幕像素, 会按缩放换算)
    private const float EdgeSnapPx = 3f;

    // ===== 绘图资源 (每帧复用, 避免 Paint/MouseMove 里反复分配 GDI 对象) =====
    private static readonly Font StatusFont = new("Microsoft YaHei UI", 9f);
    private static readonly SolidBrush ImageBgBrush = new(Color.FromArgb(255, 38, 41, 47));
    private static readonly Pen ImageBorderPen = new(Color.FromArgb(255, 70, 74, 82));
    private static readonly SolidBrush StatusBgBrush = new(Color.FromArgb(190, 30, 33, 38));
    private static readonly SolidBrush SelBrush = new(Color.FromArgb(90, 33, 150, 243));
    private static readonly Pen SelPen = new(Color.FromArgb(255, 33, 150, 243), 2f);
    private static readonly SolidBrush StrongSelBrush = new(Color.FromArgb(160, 33, 150, 243));
    private static readonly Pen StrongSelPen = new(Color.FromArgb(255, 33, 150, 243), 1.4f);
    private static readonly Pen HoverPen = new(Color.FromArgb(255, 255, 193, 7), 1.6f) { DashStyle = DashStyle.Dash };
    private static readonly Pen IdlePen = new(Color.FromArgb(160, 33, 150, 243), 1.2f);

    private readonly ToolStrip _toolStrip = new();
    private readonly ToolStripButton _zoomOut = new();
    private readonly ToolStripButton _zoomIn = new();
    private readonly ToolStripButton _zoomReset = new();
    private readonly ToolStripLabel _zoomLabel = new();
    private readonly ToolStripButton _selectAll = new();
    private readonly ToolStripButton _copyAll = new();
    private readonly ToolStripButton _copySelection = new();
    private readonly ToolStripButton _saveImage = new();
    private readonly ToolStripButton _colsebtn = new();
    private string _statusText = string.Empty; // 右下角状态提示

    /// <summary>
    /// 初始化窗口: 无标题栏 (边缘可缩放), 初始按图片 1:1 显示 (超出工作区则收缩),
    /// 显示后自动开始后台 OCR
    /// </summary>
    public OcrResultForm(Bitmap source)
    {
        _src = source;
        Text = "SnipasteOCR";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None; // 无标题栏, 边缘细边框可缩放
        BackColor = Color.FromArgb(24, 26, 30);
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        BuildToolStrip();
        Controls.Add(_toolStrip);
        // 最小宽度 = 工具栏完整宽度, 小截图时按钮不会被挤掉/折叠进溢出菜单
        MinimumSize = new Size(Math.Max(320, _toolStrip.GetPreferredSize(new Size(0, _toolStrip.Height)).Width + 16), 140);
        // 初始大小: 图片原始尺寸 (1:1 显示) + 工具栏
        Size = SizeFromImage();

        _minScale = ComputeFitScale();
        _scale = _minScale;
        UpdateZoomLabel();
        SetStatus("正在识别\u2026");

        // 引擎状态可能从后台线程推送; 保存委托引用, 关窗时退订,
        // 否则单例会一直持有本窗体 (多个结果窗还会互相刷状态栏)
        _onEngineStatus = OnEngineStatus;
        OcrService.Instance.StatusChanged += _onEngineStatus;

        Shown += (_, _) => StartOcr();
    }

    /// <summary>引擎状态回调: 切回 UI 线程刷新状态栏; 窗口正在关闭时静默忽略</summary>
    private void OnEngineStatus(string text)
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try { BeginInvoke(() => SetStatus(text)); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { } // 句柄在检查后瞬间销毁
    }

    /// <summary>构建工具栏: 缩放 / 全选 / 复制 / 保存 / 关闭</summary>
    private void BuildToolStrip()
    {
        _toolStrip.GripStyle = ToolStripGripStyle.Hidden;
        _toolStrip.RenderMode = ToolStripRenderMode.Professional;
        _toolStrip.Renderer = new DarkToolStripRenderer();
        _toolStrip.BackColor = Color.FromArgb(38, 41, 47);
        _toolStrip.ForeColor = Color.FromArgb(226, 230, 236);

        _zoomOut.Text = "-";
        _zoomOut.ToolTipText = "缩小 ( - )";
        _zoomOut.Click += (_, _) => Zoom(1f / 1.25f);

        _zoomLabel.Text = "100%";
        _zoomLabel.AutoSize = false;
        _zoomLabel.Width = 52;
        _zoomLabel.TextAlign = ContentAlignment.MiddleCenter;

        _zoomIn.Text = "+";
        _zoomIn.ToolTipText = "放大 ( + )";
        _zoomIn.Click += (_, _) => Zoom(1.25f);

        _zoomReset.Text = "适应";
        _zoomReset.ToolTipText = "适应窗口 ( 0 )";
        _zoomReset.Click += (_, _) => { _scale = _minScale; FitWindowToImage(); UpdateZoomLabel(); Invalidate(); };

        _selectAll.Text = "全选";
        _selectAll.ToolTipText = "选择全部识别结果 ( Ctrl+A )";
        _selectAll.Click += (_, _) => { _selected.Clear(); _partial = null; for (int i = 0; i < _lines.Length; i++) _selected.Add(i); Invalidate(); };

        _copySelection.Text = "复制选中";
        _copySelection.ToolTipText = "复制选中文本 ( Ctrl+C )";
        _copySelection.Click += (_, _) => CopyText(GetSelectedText());

        _copyAll.Text = "复制全部";
        _copyAll.ToolTipText = "复制全部识别文本";
        _copyAll.Click += (_, _) => CopyText(GetAllText());

        _saveImage.Text = "保存图片";
        _saveImage.ToolTipText = "保存截图为 PNG";
        _saveImage.Click += (_, _) => SaveImage();

        _colsebtn.Text = "关闭";
        _colsebtn.ToolTipText = "关闭当前窗口";
        _colsebtn.Click += (_, _) => this.Close();


        _toolStrip.Items.Add(_zoomOut);
        _toolStrip.Items.Add(_zoomLabel);
        _toolStrip.Items.Add(_zoomIn);
        _toolStrip.Items.Add(_zoomReset);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_selectAll);
        _toolStrip.Items.Add(_copySelection);
        _toolStrip.Items.Add(_copyAll);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_saveImage);
        _toolStrip.Items.Add(new ToolStripSeparator());
        _toolStrip.Items.Add(_colsebtn);

    }

    /// <summary>计算当前窗口内能容纳的最大缩放比例 (不超过 100%)</summary>
    private float ComputeFitScale()
    {
        float dpi = DpiFactor();
        float availW = Math.Max(100f, (ClientSize.Width - 4) * dpi);
        float availH = Math.Max(100f, (ClientSize.Height - _toolStrip.Height - 4) * dpi);
        return Math.Min(1f, Math.Min(availW / _src.Width, availH / _src.Height));
    }

    // 系统 DPI 比例, 只查询一次; 窗口句柄创建前 DeviceDpi 仍为 0 时用它兜底
    private static readonly float _systemDpiFactor = QuerySystemDpiFactor();

    private static float QuerySystemDpiFactor()
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return g.DpiX / 96f;
    }

    // _src 为物理像素, 客户区/鼠标坐标为逻辑像素, 1:1 显示需按 DPI 换算
    // PerMonitorV2 下优先读窗口自身 DPI (属性读取, 零分配), 每帧/每次鼠标移动调用都不再建 Graphics
    private float DpiFactor()
    {
        int dpi = DeviceDpi;
        return dpi > 0 ? dpi / 96f : _systemDpiFactor;
    }

    // 初始窗口尺寸: 图片 1:1 (逻辑像素) + 工具栏; 超出屏幕工作区时按比例收缩
    private Size SizeFromImage()
    {
        float dpi = DpiFactor();
        // 物理像素图片 1:1 显示, 客户区逻辑尺寸 = 物理尺寸 / dpi
        int w = (int)Math.Round(_src.Width / dpi) + 8;
        int h = (int)Math.Round(_src.Height / dpi) + _toolStrip.Height + 8;
        Rectangle wa = SystemInformation.WorkingArea;
        float s = Math.Min(1f, Math.Min(wa.Width * 0.95f / w, wa.Height * 0.95f / h));
        if (s < 1f)
        {
            w = (int)Math.Round(w * s);
            h = (int)Math.Round(h * s);
        }
        return new Size(Math.Max(w, MinimumSize.Width), Math.Max(h, MinimumSize.Height));
    }

    private void Zoom(float factor)
    {
        _scale = Math.Clamp(_scale * factor, _minScale, 8f);
        FitWindowToImage();
        UpdateZoomLabel();
        Invalidate();
    }

    // 缩放时窗口跟着图片大小联动; 图片比窗口大 (被钳到 fit) 时窗口不变
    // 缩放时窗口跟着图片显示大小联动: 放大窗口变大, 缩小窗口变小
    /// <summary>按当前缩放比例联动窗口尺寸; 放不下时保持窗口大小 (图片居中裁切)</summary>
    private void FitWindowToImage()
    {
        float dpi = DpiFactor();
        int newW = Math.Max(MinimumSize.Width, (int)Math.Round(_src.Width * _scale / dpi) + 8);
        int newH = Math.Max(MinimumSize.Height, (int)Math.Round(_src.Height * _scale / dpi) + _toolStrip.Height + 8);
        if (newW == ClientSize.Width && newH == ClientSize.Height)
            return; // 尺寸没变
        // 必须用窗口所在屏幕的工作区: SystemInformation.WorkingArea 永远是主屏,
        // 副屏 (负坐标) 的窗口会被下面的钳制逻辑拉回主屏
        var wa = Screen.FromControl(this).WorkingArea;
        if (newW > wa.Width || newH > wa.Height)
            return; // 超出屏幕工作区, 窗口不再变大 (图片按窗口居中裁切)
        // 保持左上角不动, 限制在工作区内
        int x = Math.Min(Location.X, wa.Right - newW);
        int y = Math.Min(Location.Y, wa.Bottom - newH);
        if (x < wa.Left) x = wa.Left;
        if (y < wa.Top) y = wa.Top;
        Location = new Point(x, y);
        Size = new Size(newW, newH);
    }

    // 窗口被手动缩放/移动后: 1:1 能放下就自动放大到 1:1 ("联动"的另一半)
    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        float fit = ComputeFitScale();
        _minScale = fit;
        if (_scale < fit)
        {
            _scale = fit;
            UpdateZoomLabel();
        }
        Invalidate();
    }

    /// <summary>更新工具栏上的缩放比例标签</summary>
    private void UpdateZoomLabel()
    {
        _zoomLabel.Text = $"{(int)Math.Round(_scale * 100)}%";
    }

    // ===== 坐标换算 (图片以缩放后尺寸居中绘制) =====

    /// <summary>图片在客户区内的居中矩形 (物理像素, 绘制直接可用)</summary>
    private RectangleF ImageRect()
    {
        // 返回物理像素坐标 (绘制时直接可用)
        float dpi = DpiFactor();
        float w = _src.Width * _scale;
        float h = _src.Height * _scale;
        float x = (ClientSize.Width * dpi - w) / 2f;
        float y = _toolStrip.Height * dpi + (ClientSize.Height * dpi - _toolStrip.Height * dpi - h) / 2f;
        return new RectangleF(x, y, w, h);
    }

    // 4 点多边形 (原图坐标 -> 客户区坐标)
    private PointF[] BoxToClientPoints(PaddleOcrDetectionBox box)
    {
        var ir = ImageRect();
        float dpi = DpiFactor();
        return new[]
        {
            new PointF(((float)box.X1 * _scale + ir.X) / dpi, ((float)box.Y1 * _scale + ir.Y) / dpi),
            new PointF(((float)box.X2 * _scale + ir.X) / dpi, ((float)box.Y2 * _scale + ir.Y) / dpi),
            new PointF(((float)box.X3 * _scale + ir.X) / dpi, ((float)box.Y3 * _scale + ir.Y) / dpi),
            new PointF(((float)box.X4 * _scale + ir.X) / dpi, ((float)box.Y4 * _scale + ir.Y) / dpi),
        };
    }

    // ===== 绘制 =====

    /// <summary>渲染原图 + 识别框叠加: 选中=蓝色填充, 部分选中=加深高亮, 悬停=虚线, 其余=淡蓝边框</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        // ImageRect 返回物理像素坐标, 绘制需换算回逻辑像素 (DPI 感知)
        float dpi = DpiFactor();
        var ir = ImageRect();
        var cr = new RectangleF(ir.X / dpi, ir.Y / dpi, ir.Width / dpi, ir.Height / dpi);
        g.FillRectangle(ImageBgBrush, cr);
        g.DrawRectangle(ImageBorderPen, cr.X - 0.5f, cr.Y - 0.5f, cr.Width + 1f, cr.Height + 1f);

        if (_scale >= 0.95f)
        {
            g.DrawImage(_src, cr);
        }
        else
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_src, cr);
        }

        if (_ocrDone)
        {
            for (int i = 0; i < _lines.Length; i++)
            {
                if (string.IsNullOrEmpty(_lines[i].Text))
                    continue;

                var pts = BoxToClientPoints(_lines[i].Box);
                bool selected = _selected.Contains(i);
                bool hover = i == _hover;

                if (selected)
                {
                    g.FillPolygon(SelBrush, pts);
                    g.DrawPolygon(SelPen, pts);
                    // 部分选中: 再高亮行内的字符范围
                    if (_partial is { } p && p.Line == i)
                    {
                        var cp = CharRangePoints(i, p.Start, p.End);
                        g.FillPolygon(StrongSelBrush, cp);
                        g.DrawPolygon(StrongSelPen, cp);
                    }
                }
                else if (hover)
                    g.DrawPolygon(HoverPen, pts);
                else
                    g.DrawPolygon(IdlePen, pts);
            }
        }
        DrawStatus(g);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { /* OnPaint 内已填充背景 */ }

    // 右下角状态提示 (半透明底 + 浅色文字)
    private void DrawStatus(Graphics g)
    {
        if (string.IsNullOrEmpty(_statusText))
            return;
        Size ts = TextRenderer.MeasureText(_statusText, StatusFont);
        int padX = 10, padY = 4;
        int bw = ts.Width + padX * 2, bh = ts.Height + padY * 2;
        int bx = ClientSize.Width - bw - 8;
        int by = ClientSize.Height - bh - 8;
        if (bx < 4) bx = 4;
        g.FillRectangle(StatusBgBrush, bx, by, bw, bh);
        TextRenderer.DrawText(g, _statusText, StatusFont, new Point(bx + padX, by + padY), Color.FromArgb(226, 230, 236), Color.FromArgb(190, 30, 33, 38), TextFormatFlags.EndEllipsis);
    }

    private void SetStatus(string text)
    {
        if (_statusText == text)
            return;
        _statusText = text;
        Invalidate(); // 右下角状态需重绘
    }

    // ===== 鼠标交互 =====

    /// <summary>鼠标命中检测: 客户区坐标换算到原图坐标后, 从上层到下层的四边形逐个测试</summary>
    private int HitTest(Point clientPt)
    {
        if (!_ocrDone)
            return -1;

        var ir = ImageRect();
        // 逻辑客户区坐标 -> 物理像素 -> 原图坐标
        float dpi = DpiFactor();
        float ix = (clientPt.X * dpi - ir.X) / _scale;
        float iy = (clientPt.Y * dpi - ir.Y) / _scale;

        // 从最后绘制的框开始命中 (后者在上层)
        for (int i = _lines.Length - 1; i >= 0; i--)
        {
            if (string.IsNullOrEmpty(_lines[i].Text))
                continue;
            if (IsInBox(_lines[i].Box, ix, iy))
                return i;
        }
        return -1;
    }

    // 点在 4 边形内 (射线法)
    private static bool IsInBox(PaddleOcrDetectionBox box, float x, float y)
    {
        float[] xs = { box.X1, box.X2, box.X3, box.X4 };
        float[] ys = { box.Y1, box.Y2, box.Y3, box.Y4 };
        bool inside = false;
        for (int i = 0, j = 3; i < 4; j = i++)
        {
            if ((ys[i] > y) != (ys[j] > y))
            {
                float t = (y - ys[j]) / (ys[i] - ys[j]);
                float xi = xs[j] + t * (xs[i] - xs[j]);
                if (x < xi)
                    inside = !inside;
            }
        }
        return inside;
    }

    // ===== 字符定位: 检测框是 4 边形, 按字符宽度权重把字符投影到行内位置 =====

    /// <summary>字符宽度权重: 空格窄, 半角字符约 0.6 倍, 全角字符 1.0 倍 (用于行内字符定位)</summary>
    private static float CharWeight(char c) => c == ' ' || c == '\u3000' ? 0.35f : (c < 256 ? 0.6f : 1.0f);

    /// <summary>预计算每行字符的累计宽度权重表, 供字符命中/高亮插值使用</summary>
    private static float[][] BuildCharWeights(PaddleOcrLine[] lines)
    {
        var cum = new float[lines.Length][];
        for (int i = 0; i < lines.Length; i++)
        {
            string t = lines[i].Text;
            var w = new float[t.Length + 1];
            for (int j = 0; j < t.Length; j++)
                w[j + 1] = w[j] + CharWeight(t[j]);
            cum[i] = w;
        }
        return cum;
    }

    // 点在边 (A->B) 上的投影参数 u (0..1)
    private static float ProjU(float ax, float ay, float bx, float by, float x, float y)
    {
        float dx = bx - ax, dy = by - ay;
        float len2 = dx * dx + dy * dy;
        if (len2 < 1e-6f) return 0f;
        return Math.Clamp(((x - ax) * dx + (y - ay) * dy) / len2, 0f, 1f);
    }

    // 原图坐标 -> 行内字符索引 (0..n, n = 文本长度)
    /// <summary>原图坐标在检测框行内方向上的归一化位置 (0=行首, 1=行尾), 处理 180 度旋转</summary>
    private int CharIndexAt(int line, float ix, float iy)
    {
        var cum = _lineCumW[line];
        if (cum.Length < 2) return 0;
        var b = _lines[line].Box;
        float u = (ProjU(b.X1, b.Y1, b.X2, b.Y2, ix, iy) + ProjU(b.X4, b.Y4, b.X3, b.Y3, ix, iy)) / 2f;
        if (_lines[line].AppliedRotationDegrees == 180)
            u = 1f - u; // 180 度旋转时文字方向与框顶边相反
        float target = u * cum[cum.Length - 1];
        // cum 有 Length+1 项 (含末尾的总宽度), 遍历到最后一项才能表示"行尾之后"这个插入点,
        // 否则返回值最多是 Length-1, 拖选整行会稳定少掉最后一个字符
        int idx = 0;
        for (int k = 0; k < cum.Length; k++)
            if (cum[k] <= target) idx = k;
        return idx;
    }

    // 行内字符范围 -> 高亮四边形 (逻辑客户端坐标)
    /// <summary>行内字符范围 [start, end) 对应的高亮四边形顶点</summary>
    private PointF[] CharRangePoints(int line, int start, int end)
    {
        var ir = ImageRect();
        float dpi = DpiFactor();
        var b = _lines[line].Box;
        var cum = _lineCumW[line];
        float total = cum[cum.Length - 1];
        float t0 = total > 0 ? cum[start] / total : 0f;
        float t1 = total > 0 ? cum[Math.Min(end, cum.Length - 1)] / total : 1f;
        if (_lines[line].AppliedRotationDegrees == 180)
        {
            (t0, t1) = (1f - t1, 1f - t0);
        }
        float uA = Math.Min(t0, t1), uB = Math.Max(t0, t1);
        // 插值点先算原图坐标再整体乘 _scale (与 BoxToClientPoints 一致); 旧写法只对偏移乘 scale, 非 1:1 时错位
        PointF Top(float u) => new((((float)b.X1 + ((float)b.X2 - (float)b.X1) * u) * _scale + ir.X) / dpi,
                                   (((float)b.Y1 + ((float)b.Y2 - (float)b.Y1) * u) * _scale + ir.Y) / dpi);
        PointF Bot(float u) => new((((float)b.X4 + ((float)b.X3 - (float)b.X4) * u) * _scale + ir.X) / dpi,
                                   (((float)b.Y4 + ((float)b.Y3 - (float)b.Y4) * u) * _scale + ir.Y) / dpi);
        return new[] { Top(uA), Top(uB), Bot(uB), Bot(uA) };
    }

    /// <summary>左键按下: 空白处=清除选中/拖动窗口, 文本块上=Shift 多选 或 进入字符级拖选</summary>
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
            return;

        int hit = HitTest(e.Location);
        if (hit < 0)
        {
            if ((Control.ModifierKeys & Keys.Shift) == 0)
            {
                _selected.Clear();
                Invalidate();
            }
            // 无边框窗体: 按住空白处拖动可移动窗口
            _draggingMove = true;
            _dragStartScreen = Cursor.Position;
            _dragStartLoc = Location;
            return;
        }

        if ((Control.ModifierKeys & Keys.Shift) != 0)
        {
            if (_selected.Contains(hit)) _selected.Remove(hit);
            else _selected.Add(hit);
        }
        else
        {
            // 进入拖选; 未移动时 (见 OnMouseUp) 视为单击选中整行
            _charDrag = true;
            _charDragMoved = false;
            _dragLine = hit;
            var ir = ImageRect();
            float dpi = DpiFactor();
            _dragAnchorChar = CharIndexAt(hit, (e.X * dpi - ir.X) / _scale, (e.Y * dpi - ir.Y) / _scale);
            _dragAnchorClient = e.Location;
            _selected.Clear();
            _selected.Add(hit); // 整行淡高亮 + 行内字符强高亮
            _partial = null;
        }
        Invalidate();
    }

    /// <summary>鼠标移动: 拖动窗口 / 字符级拖选实时更新选区 / hover 提示</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_draggingMove)
        {
            if (e.Button == MouseButtons.Left)
            {
                // 用绝对屏幕坐标计算, 避免窗口移动后客户端坐标基准变化导致抖动
                Location = new Point(_dragStartLoc.X + Cursor.Position.X - _dragStartScreen.X,
                                    _dragStartLoc.Y + Cursor.Position.Y - _dragStartScreen.Y);
                return; // 拖动中不做 hover 检测, 减少重绘
            }
            else
            {
                _draggingMove = false;
                return;
            }
        }
        if (_charDrag)
        {
            if (e.Button == MouseButtons.Left)
            {
                // 拖选: 更新当前行内的字符范围
                if (_dragLine >= 0)
                {
                    // 图片矩形与 DPI 比例每次移动只取一次 (原来一个表达式里重复算了好几遍)
                    var ir = ImageRect();
                    float dpi = DpiFactor();
                    float imgX = (e.X * dpi - ir.X) / _scale, imgY = (e.Y * dpi - ir.Y) / _scale;
                    if (!IsInBox(_lines[_dragLine].Box, imgX, imgY))
                    {
                        _charDrag = false; // 拖出文本块结束拖选
                        return;
                    }
                    if (Math.Abs(e.X - _dragAnchorClient.X) + Math.Abs(e.Y - _dragAnchorClient.Y) >= 3)
                        _charDragMoved = true;
                    if (_charDragMoved)
                    {
                        var box = _lines[_dragLine].Box;
                        string t = _lines[_dragLine].Text;
                        int cur = CharIndexAt(_dragLine, imgX, imgY);
                        // 检测框右边缘就是最后一个字的右边界, 而射线法把边界上的点算作框外,
                        // 于是"最后一个字之后"这个插入点永远落在框内取不到 (拖选整行会少最后一个字)。
                        // 所以拖到左右边缘附近时直接贴到行尾/行首; 阈值按缩放折算, 保证屏幕上手感一致
                        float left = Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4));
                        float right = Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4));
                        float snap = EdgeSnapPx / Math.Max(_scale, 0.01f);
                        bool flipped = _lines[_dragLine].AppliedRotationDegrees == 180; // 180 度行: 文字方向与 x 轴相反
                        if (imgX > right - snap)
                            cur = flipped ? 0 : t.Length;
                        else if (imgX < left + snap)
                            cur = flipped ? t.Length : 0;
                        int a = _dragAnchorChar, b = cur;
                        _partial = (_dragLine, Math.Min(a, b), Math.Max(a, b));
                        Invalidate();
                    }
                }
                return;
            }
            _charDrag = false;
            return;
        }
        int hit = HitTest(e.Location);
        if (hit != _hover)
        {
            _hover = hit;
            if (hit >= 0)
            {
                Cursor = Cursors.Hand;
                SetStatus(_lines[hit].Text);
            }
            else
            {
                Cursor = Cursors.Default;
                UpdateIdleStatus();
            }
            Invalidate();
        }
    }

    /// <summary>Ctrl+滚轮以 1.15 倍步长缩放</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if ((Control.ModifierKeys & Keys.Control) == 0)
            return;
        Zoom(e.Delta > 0 ? 1.15f : 1f / 1.15f);
    }

    /// <summary>左键松开: 未拖动的字符级按下视为单击 (整行选中); 点击空白处清空选中</summary>
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            _draggingMove = false;
        if (_charDrag && e.Button == MouseButtons.Left)
        {
            _charDrag = false;
            if (!_charDragMoved)
            {
                // 未拖动 = 单击: 选中整行
                if (_dragLine >= 0)
                {
                    _selected.Clear();
                    _selected.Add(_dragLine);
                    _partial = null;
                    Invalidate();
                }
                else
                {
                    _selected.Clear();
                    _partial = null;
                    Invalidate();
                }
            }
            _dragLine = -1;
            _charDragMoved = false;
            UpdateIdleStatus();
        }
    }

    // 无边框窗体: 边缘 6 像素内返回对应命中区, 由系统处理缩放并显示缩放光标;
    // 另外在 WM_KEYDOWN 兜底处理 Ctrl+C / Ctrl+A (手动消息循环下 ProcessCmdKey 可能不生效)
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        const int WM_KEYDOWN = 0x0100;
        if (m.Msg == WM_NCHITTEST && IsHandleCreated)
        {
            const int margin = 6;
            int lp = m.LParam.ToInt32();
            Point pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)(lp >> 16)));
            bool l = pt.X < margin, r = pt.X >= ClientSize.Width - margin;
            bool t = pt.Y < margin, b = pt.Y >= ClientSize.Height - margin;
            if (l && t) { m.Result = (IntPtr)13; return; } // HTTOPLEFT
            if (r && t) { m.Result = (IntPtr)14; return; } // HTTOPRIGHT
            if (l && b) { m.Result = (IntPtr)16; return; } // HTBOTTOMLEFT
            if (r && b) { m.Result = (IntPtr)17; return; } // HTBOTTOMRIGHT
            if (l) { m.Result = (IntPtr)10; return; }     // HTLEFT
            if (r) { m.Result = (IntPtr)11; return; }     // HTRIGHT
            if (t) { m.Result = (IntPtr)12; return; }     // HTTOP
            if (b) { m.Result = (IntPtr)15; return; }     // HTBOTTOM
        }
        else if (m.Msg == WM_KEYDOWN && IsHandleCreated)
        {
            int key = (int)m.WParam.ToInt64();
            bool ctrl = (User32.GetKeyState(0x11) & 0x8000) != 0; // VK_CONTROL 高位 = 当前按下
            if (ctrl && key == 0x43)
            {
                CopyText(GetSelectedText());
                m.Result = (IntPtr)0;
                return;
            }
            if (ctrl && key == 0x41)
            {
                SelectAll();
                m.Result = (IntPtr)0;
                return;
            }
        }
        base.WndProc(ref m);
    }

    // ===== 键盘 =====

    /// <summary>快捷键处理: Ctrl+C 复制选中 / Ctrl+A 全选 / +/- 缩放 / 0 适应 / Esc 关闭</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        const int WM_KEYDOWN = 0x0100;
        if (msg.Msg != WM_KEYDOWN)
            return base.ProcessCmdKey(ref msg, keyData);

        switch (keyData)
        {
            case Keys.Control | Keys.C:
                CopyText(GetSelectedText());
                return true;
            case Keys.Control | Keys.A:
                SelectAll();
                //Invalidate();
                return true;
            case Keys.Add:
            case Keys.Oemplus:
                Zoom(1.25f);
                return true;
            case Keys.Subtract:
            case Keys.OemMinus:
                Zoom(1f / 1.25f);
                return true;
            case Keys.D0:
            case Keys.NumPad0:
                _scale = _minScale;
                FitWindowToImage();
                UpdateZoomLabel();
                Invalidate();
                return true;
            case Keys.Escape:
                Close();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ===== 文本 =====

    /// <summary>全选: 清空并选中全部识别行 (Ctrl+A / 工具栏全选按钮)</summary>
    private void SelectAll()
    {
        _selected.Clear();
        _partial = null;
        for (int i = 0; i < _lines.Length; i++) _selected.Add(i);
        Invalidate();
    }

    /// <summary>全部识别文本 (换行拼接, 忽略空行)</summary>
    private string GetAllText()
    {
        if (_lines.Length == 0)
            return string.Empty;
        return string.Join("\n", _lines.Select(l => l.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
    }

    /// <summary>当前选中的文本: 整行选中按行取, 行内部分选中取 [Start, End) 子串</summary>
    private string GetSelectedText()
    {
        if (_selected.Count == 0)
            return _partial is { } p ? _lines[p.Line].Text.Substring(p.Start, p.End - p.Start) : string.Empty;
        var parts = new List<string>();
        foreach (int i in _selected.OrderBy(i => i))
        {
            string t = _lines[i].Text;
            if (_partial is { } p && p.Line == i)
                t = t.Substring(p.Start, p.End - p.Start);
            if (t.Length > 0)
                parts.Add(t);
        }
        return string.Join("\n", parts);
    }

    private bool HasSelection() => _selected.Count > 0 || _partial is not null;

    /// <summary>当前选中字符数 (用于状态栏提示)</summary>
    private int SelectedCharCount()
    {
        int n = 0;
        foreach (int i in _selected)
        {
            if (_partial is { } p && p.Line == i)
                n += p.End - p.Start;
            else
                n += _lines[i].Text.Length;
        }
        if (_selected.Count == 0 && _partial is { } q)
            n += q.End - q.Start;
        return n;
    }

    /// <summary>刷新右下角状态栏: 有选中显示字数, 否则显示操作提示</summary>
    private void UpdateIdleStatus()
    {
        if (!_ocrDone)
            return;
        if (HasSelection())
            SetStatus($"已选 {SelectedCharCount()} 字符 (Ctrl+C 复制)");
        else
            SetStatus($"{_lines.Length} 个文本块 · 单击/拖选 · Shift 多选 · Ctrl+滚轮缩放");
    }

    /// <summary>文本写入剪贴板并在状态栏反馈结果</summary>
    private void CopyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
                SetStatus("没有可复制的文本");
            return;
        }
        if (ClipboardGuard.TrySetText(text))
            SetStatus($"已复制 {text.Length} 字符");
        else
            SetStatus("复制失败: 剪贴板被其他程序占用, 请重试");
    }

    /// <summary>保存原图为 PNG</summary>
    private void SaveImage()
    {
        using var dlg = new SaveFileDialog
        {
            Filter = "PNG 图片|*.png",
            FileName = $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                _src.Save(dlg.FileName, System.Drawing.Imaging.ImageFormat.Png);
                SetStatus("图片已保存");
            }
            catch (Exception ex)
            {
                SetStatus("保存失败: " + ex.Message);
            }
        }
    }

    // ===== OCR =====

    /// <summary>后台线程执行 OCR, 完成后切回 UI 线程刷新识别结果; 失败时状态栏提示</summary>
    private void StartOcr()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var service = OcrService.Instance;
        // UI 线程、显示前做像素快照: 后台线程只拿 byte[], 不接触 _src,
        // 避免与 OnPaint 的 DrawImage 并发抢位图锁 (Bitmap region is already locked)
        var pixels = OcrService.TrySnapshot(_src, out var w, out var h, out var stride);
        if (pixels is null)
        {
            SetStatus("截图快照失败, 无法识别");
            _ocrDone = true;
            return;
        }

        Task.Run(() =>
        {
            try
            {
                var result = service.Recognize(pixels, w, h, stride, token);
                if (token.IsCancellationRequested)
                    return;
                SafeBeginInvoke(() =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    _lines = result.Lines;
                    _selected.Clear();
                    _partial = null;
                    _lineCumW = BuildCharWeights(_lines);
                    _hover = -1;
                    _ocrDone = true;
                    _minScale = ComputeFitScale();
                    if (_scale < _minScale) _scale = _minScale;
                    UpdateZoomLabel();
                    UpdateIdleStatus();
                    Invalidate();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                SafeBeginInvoke(() =>
                {
                    SetStatus("识别失败: " + ex.Message);
                    _ocrDone = true;
                });
            }
            finally
            {
                // 全幅 BGRA 快照可达数十 MB, 推理一结束就放开引用让 GC 能回收
                pixels = null;
            }
        });
    }

    /// <summary>向 UI 线程投递回调; 窗口在检查与投递之间关闭时静默丢弃, 不让后台任务抛未观察异常</summary>
    private void SafeBeginInvoke(Action action)
    {
        if (!IsHandleCreated || IsDisposed)
            return;
        try { BeginInvoke(action); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    /// <summary>取消 OCR 任务并释放位图</summary>
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        // 引擎是常驻单例: 不退订的话它会一直持有本窗体, 多个结果窗还会互相刷状态栏
        if (_onEngineStatus is not null)
        {
            OcrService.Instance.StatusChanged -= _onEngineStatus;
            _onEngineStatus = null;
        }
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _src.Dispose();
        base.OnFormClosed(e);
    }
}

/// <summary>
/// 深色工具栏渲染器: 文字浅色, 悬停/按下用蓝色高亮
/// </summary>
internal sealed class DarkToolStripRenderer : ToolStripProfessionalRenderer
{
    public DarkToolStripRenderer() : base(new DarkColorTable()) { }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // 统一浅色文字 (含状态标签/缩放比例标签)
        e.TextColor = e.Item.Enabled ? Color.FromArgb(226, 230, 236) : Color.FromArgb(110, 114, 120);
        base.OnRenderItemText(e);
    }
}

internal sealed class DarkColorTable : ProfessionalColorTable
{
    private static readonly Color Bg = Color.FromArgb(38, 41, 47);
    private static readonly Color Hover = Color.FromArgb(50, 54, 62);
    private static readonly Color Active = Color.FromArgb(28, 74, 128);

    public override Color ToolStripGradientBegin => Bg;
    public override Color ToolStripGradientMiddle => Bg;
    public override Color ToolStripGradientEnd => Bg;
    public override Color ToolStripBorder => Color.FromArgb(56, 60, 68);
    public override Color ToolStripDropDownBackground => Bg;
    public override Color ImageMarginGradientBegin => Bg;
    public override Color ImageMarginGradientMiddle => Bg;
    public override Color ImageMarginGradientEnd => Bg;
    public override Color SeparatorDark => Color.FromArgb(60, 64, 72);
    public override Color SeparatorLight => Color.FromArgb(60, 64, 72);
    public override Color ButtonSelectedHighlight => Hover;
    public override Color ButtonSelectedGradientBegin => Hover;
    public override Color ButtonSelectedGradientEnd => Hover;
    public override Color ButtonPressedGradientBegin => Active;
    public override Color ButtonPressedGradientEnd => Active;
    public override Color ButtonSelectedBorder => Color.FromArgb(255, 33, 150, 243);
    public override Color ButtonPressedBorder => Color.FromArgb(255, 33, 150, 243);
}
