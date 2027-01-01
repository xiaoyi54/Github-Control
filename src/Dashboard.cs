using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GitHubProxy
{
    internal static class DashboardPalette
    {
        public static readonly Color Background = Color.FromArgb(15, 23, 42);
        public static readonly Color Panel = Color.FromArgb(30, 41, 59);
        public static readonly Color Border = Color.FromArgb(51, 65, 85);
        public static readonly Color Text = Color.FromArgb(226, 232, 240);
        public static readonly Color Muted = Color.FromArgb(148, 163, 184);
        public static readonly Color Accent = Color.FromArgb(56, 189, 248);
        public static readonly Color Green = Color.FromArgb(52, 211, 153);
        public static readonly Color Amber = Color.FromArgb(251, 191, 36);
        public static readonly Color Red = Color.FromArgb(248, 113, 113);

        public static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            if (radius <= 0.1f)
            {
                path.AddRectangle(rect);
                return path;
            }
            float d = radius * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class MetricCard : Control
    {
        readonly float scale;
        readonly Color accent;
        readonly string caption;
        readonly Font captionFont;
        readonly Font valueFont;
        readonly Font detailFont;
        string valueText = "—";
        string detailText = "等待采样…";
        bool alert;

        public MetricCard(string caption, Color accent, float scale)
        {
            this.caption = caption ?? "";
            this.accent = accent;
            this.scale = scale > 0.1f ? scale : 1f;
            captionFont = new Font("Microsoft YaHei UI", 9F * this.scale);
            valueFont = new Font("Microsoft YaHei UI", 20F * this.scale, FontStyle.Bold);
            detailFont = new Font("Microsoft YaHei UI", 8.5F * this.scale);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = DashboardPalette.Background;
            TabStop = false;
        }

        public string ValueText
        {
            get { return valueText; }
            set
            {
                string next = value ?? "";
                if (next == valueText) return;
                valueText = next;
                Invalidate();
            }
        }

        public string DetailText
        {
            get { return detailText; }
            set
            {
                string next = value ?? "";
                if (next == detailText) return;
                detailText = next;
                Invalidate();
            }
        }

        public bool Alert
        {
            get { return alert; }
            set { if (alert != value) { alert = value; Invalidate(); } }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF rect = new RectangleF(0, 0, Width - 1f, Height - 1f);
            using (GraphicsPath path = DashboardPalette.RoundedRect(rect, 12f * scale))
            using (SolidBrush fill = new SolidBrush(DashboardPalette.Panel))
            {
                g.FillPath(fill, path);
                using (Pen border = new Pen(DashboardPalette.Border, 1f))
                    g.DrawPath(border, path);
            }

            float dotSize = 8f * scale;
            using (SolidBrush dot = new SolidBrush(alert ? DashboardPalette.Red : accent))
                g.FillEllipse(dot, 18f * scale, 19f * scale, dotSize, dotSize);

            Rectangle captionRect = new Rectangle((int)(34f * scale), (int)(14f * scale), Width - (int)(48f * scale), (int)(22f * scale));
            TextRenderer.DrawText(g, caption, captionFont, captionRect, DashboardPalette.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            Color valueColor = alert ? DashboardPalette.Red : (valueText == "—" ? DashboardPalette.Muted : accent);
            Rectangle valueRect = new Rectangle((int)(16f * scale), (int)(40f * scale), Width - (int)(30f * scale), (int)(36f * scale));
            TextRenderer.DrawText(g, valueText, valueFont, valueRect, valueColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            Rectangle detailRect = new Rectangle((int)(18f * scale), (int)(80f * scale), Width - (int)(36f * scale), (int)(22f * scale));
            TextRenderer.DrawText(g, detailText, detailFont, detailRect, DashboardPalette.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { captionFont.Dispose(); } catch { }
                try { valueFont.Dispose(); } catch { }
                try { detailFont.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class LatencyChart : Control
    {
        public static readonly Color ProxyColor = DashboardPalette.Amber;
        public static readonly Color WarpColor = DashboardPalette.Green;
        public static readonly Color GitHubColor = DashboardPalette.Accent;

        readonly float scale;
        readonly Font legendFont;
        readonly Font tickFont;
        readonly Font emptyFont;
        readonly ToolTip tip;
        List<LatencySample> samples = new List<LatencySample>();
        int hoverIndex = -1;
        RectangleF plotArea = RectangleF.Empty;
        float stepX;
        float plotLeft;
        float plotRight;
        int count;

        public LatencyChart(float scale)
        {
            this.scale = scale > 0.1f ? scale : 1f;
            legendFont = new Font("Microsoft YaHei UI", 8.5F * this.scale);
            tickFont = new Font("Microsoft YaHei UI", 8F * this.scale);
            emptyFont = new Font("Microsoft YaHei UI", 9.5F * this.scale);
            tip = new ToolTip();
            tip.InitialDelay = 150;
            tip.ReshowDelay = 50;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = DashboardPalette.Background;
            TabStop = false;
        }

        public void SetSamples(List<LatencySample> next)
        {
            samples = next ?? new List<LatencySample>();
            if (hoverIndex >= samples.Count) hoverIndex = -1;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int nextIndex = -1;
            if (count > 0 && plotArea.Width > 0 && plotArea.Contains(e.Location))
            {
                if (count == 1) nextIndex = 0;
                else
                {
                    float ratio = (e.X - plotLeft) / Math.Max(1f, plotRight - plotLeft);
                    nextIndex = (int)Math.Round(ratio * (count - 1));
                    if (nextIndex < 0) nextIndex = 0;
                    if (nextIndex > count - 1) nextIndex = count - 1;
                }
            }
            if (nextIndex == hoverIndex) return;
            hoverIndex = nextIndex;
            tip.SetToolTip(this, hoverIndex >= 0 ? BuildTooltip(samples[hoverIndex]) : "");
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex != -1)
            {
                hoverIndex = -1;
                tip.SetToolTip(this, "");
                Invalidate();
            }
        }

        static string BuildTooltip(LatencySample sample)
        {
            if (sample == null) return "";
            StringBuilder sb = new StringBuilder();
            sb.Append(sample.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            if (sample.Skipped || !sample.ManagerRunning)
            {
                sb.Append("\n代理未运行（未探测）");
                return sb.ToString();
            }
            sb.Append("\n本地代理：").Append(LatencyPresentation.ValueText(sample, LatencyMetric.Proxy));
            sb.Append("\nWARP：").Append(LatencyPresentation.ValueText(sample, LatencyMetric.Warp));
            sb.Append("\nGitHub：").Append(LatencyPresentation.ValueText(sample, LatencyMetric.GitHub));
            if (!sample.WarpOk && !string.IsNullOrEmpty(sample.WarpError))
                sb.Append("\nWARP 错误：").Append(DiagnosticReportBuilder.OneLine(sample.WarpError, ""));
            else if (!sample.GitHubOk && !string.IsNullOrEmpty(sample.GitHubError))
                sb.Append("\nGitHub 错误：").Append(DiagnosticReportBuilder.OneLine(sample.GitHubError, ""));
            return sb.ToString();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(DashboardPalette.Background);
            RectangleF panel = new RectangleF(0, 0, Width - 1f, Height - 1f);
            using (GraphicsPath path = DashboardPalette.RoundedRect(panel, 12f * scale))
            using (SolidBrush fill = new SolidBrush(DashboardPalette.Panel))
            {
                g.FillPath(fill, path);
                using (Pen border = new Pen(DashboardPalette.Border, 1f)) g.DrawPath(border, path);
            }

            int n = samples.Count;
            count = n;
            plotLeft = 58f * scale;
            plotRight = Width - 20f * scale;
            float plotTop = 48f * scale;
            float plotBottom = Height - 34f * scale;
            if (plotRight - plotLeft < 40f || plotBottom - plotTop < 30f) return;
            plotArea = new RectangleF(plotLeft, plotTop, plotRight - plotLeft, plotBottom - plotTop);

            bool anyFailure = false;
            double maxMs = 0;
            for (int i = 0; i < n; i++)
            {
                LatencySample s = samples[i];
                if (s == null || s.Skipped || !s.ManagerRunning) continue;
                if (!s.ProxyOk || !s.WarpOk || !s.GitHubOk) anyFailure = true;
                if (s.ProxyOk && s.ProxyMs > maxMs) maxMs = s.ProxyMs;
                if (s.WarpOk && s.WarpMs > maxMs) maxMs = s.WarpMs;
                if (s.GitHubOk && s.GitHubMs > maxMs) maxMs = s.GitHubMs;
            }
            double axisMax = NiceAxisMax(maxMs);

            // Legend row.
            float legendX = 22f * scale;
            float legendY = 14f * scale;
            legendX = DrawLegendItem(g, legendX, legendY, ProxyColor, "本地代理") + 16f * scale;
            legendX = DrawLegendItem(g, legendX, legendY, WarpColor, "WARP 隧道") + 16f * scale;
            legendX = DrawLegendItem(g, legendX, legendY, GitHubColor, "GitHub 访问") + 16f * scale;
            if (anyFailure) DrawLegendItem(g, legendX, legendY, DashboardPalette.Red, "有失败");
            string rightText = n > 0 ? "最近 " + n.ToString(CultureInfo.InvariantCulture) + " 次采样" : "暂无采样";
            Rectangle rightRect = new Rectangle((int)(Width - 220f * scale), (int)(legendY - 2f * scale), (int)(198f * scale), (int)(20f * scale));
            TextRenderer.DrawText(g, rightText, legendFont, rightRect, DashboardPalette.Muted,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // Horizontal grid and Y labels.
            using (Pen grid = new Pen(DashboardPalette.Border, 1f))
            {
                for (int k = 0; k <= 4; k++)
                {
                    double value = axisMax * k / 4.0;
                    float y = plotBottom - (float)(value / axisMax) * (plotBottom - plotTop);
                    g.DrawLine(grid, plotLeft, y, plotRight, y);
                    Rectangle labelRect = new Rectangle(0, (int)(y - 9f * scale), (int)(plotLeft - 9f * scale), (int)(18f * scale));
                    TextRenderer.DrawText(g, ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture), tickFont, labelRect, DashboardPalette.Muted,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
            }

            if (n == 0)
            {
                Rectangle emptyRect = new Rectangle((int)plotLeft, (int)plotTop, (int)(plotRight - plotLeft), (int)(plotBottom - plotTop));
                TextRenderer.DrawText(g, "暂无采样数据 · 打开看板后每 3 秒自动探测", emptyFont, emptyRect, DashboardPalette.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }

            float width = plotRight - plotLeft;
            stepX = n <= 1 ? 0 : width / (n - 1);
            Func<int, float> xAt = delegate(int index)
            {
                if (n <= 1) return plotLeft + width / 2f;
                return plotLeft + stepX * index;
            };

            // X labels.
            int tickCount = Math.Max(2, Math.Min(5, (int)(width / (150f * scale))));
            if (n == 1) tickCount = 1;
            List<int> tickIndexes = new List<int>();
            for (int k = 0; k < tickCount; k++)
            {
                int idx = tickCount == 1 ? 0 : (int)Math.Round(k * (n - 1) / (double)(tickCount - 1));
                if (tickIndexes.Count == 0 || tickIndexes[tickIndexes.Count - 1] != idx) tickIndexes.Add(idx);
            }
            for (int k = 0; k < tickIndexes.Count; k++)
            {
                LatencySample s = samples[tickIndexes[k]];
                if (s == null) continue;
                string text = s.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                Size textSize = TextRenderer.MeasureText(g, text, tickFont, new Size(1000, 100), TextFormatFlags.NoPadding);
                float x = xAt(tickIndexes[k]);
                float lx = x - textSize.Width / 2f;
                if (lx < 6f * scale) lx = 6f * scale;
                if (lx + textSize.Width > Width - 6f * scale) lx = Width - 6f * scale - textSize.Width;
                TextRenderer.DrawText(g, text, tickFont, new Point((int)lx, (int)(plotBottom + 7f * scale)), DashboardPalette.Muted, TextFormatFlags.NoPadding);
            }

            // Failure markers on the baseline.
            using (SolidBrush failBrush = new SolidBrush(DashboardPalette.Red))
            {
                for (int i = 0; i < n; i++)
                {
                    LatencySample s = samples[i];
                    if (s == null || s.Skipped || !s.ManagerRunning) continue;
                    if (!s.ProxyOk || !s.WarpOk || !s.GitHubOk)
                    {
                        float x = xAt(i);
                        float r = 2.5f * scale;
                        g.FillEllipse(failBrush, x - r, plotBottom - r, r * 2f, r * 2f);
                    }
                }
            }

            DrawSeries(g, LatencyMetric.Proxy, ProxyColor, xAt, axisMax, plotTop, plotBottom);
            DrawSeries(g, LatencyMetric.Warp, WarpColor, xAt, axisMax, plotTop, plotBottom);
            DrawSeries(g, LatencyMetric.GitHub, GitHubColor, xAt, axisMax, plotTop, plotBottom);

            if (hoverIndex >= 0 && hoverIndex < n)
            {
                float x = xAt(hoverIndex);
                using (Pen hover = new Pen(Color.FromArgb(148, 163, 184), 1f))
                {
                    hover.DashStyle = DashStyle.Dash;
                    g.DrawLine(hover, x, plotTop, x, plotBottom);
                }
                LatencySample hs = samples[hoverIndex];
                if (hs != null && !hs.Skipped && hs.ManagerRunning)
                {
                    DrawHoverDot(g, hs, LatencyMetric.Proxy, ProxyColor, xAt, axisMax, plotTop, plotBottom);
                    DrawHoverDot(g, hs, LatencyMetric.Warp, WarpColor, xAt, axisMax, plotTop, plotBottom);
                    DrawHoverDot(g, hs, LatencyMetric.GitHub, GitHubColor, xAt, axisMax, plotTop, plotBottom);
                }
            }
        }

        float DrawLegendItem(Graphics g, float x, float y, Color color, string text)
        {
            float r = 4.5f * scale;
            using (SolidBrush brush = new SolidBrush(color))
                g.FillEllipse(brush, x, y + 5f * scale, r * 2f, r * 2f);
            Size size = TextRenderer.MeasureText(g, text, legendFont, new Size(1000, 100), TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, text, legendFont, new Point((int)(x + r * 2f + 6f * scale), (int)(y - 1f * scale)),
                DashboardPalette.Text, TextFormatFlags.NoPadding);
            return x + r * 2f + 6f * scale + size.Width;
        }

        void DrawSeries(Graphics g, LatencyMetric metric, Color color, Func<int, float> xAt, double axisMax, float plotTop, float plotBottom)
        {
            using (Pen pen = new Pen(color, Math.Max(1.5f, 2f * scale)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                bool hasPrev = false;
                PointF prev = PointF.Empty;
                PointF lastOk = PointF.Empty;
                bool hasLastOk = false;
                for (int i = 0; i < samples.Count; i++)
                {
                    LatencySample s = samples[i];
                    if (s == null || s.Skipped || !s.ManagerRunning) { hasPrev = false; continue; }
                    bool ok;
                    double ms;
                    LatencyMetrics.Read(s, metric, out ok, out ms);
                    if (!ok) { hasPrev = false; continue; }
                    float x = xAt(i);
                    float y = plotBottom - (float)(Math.Min(ms, axisMax) / axisMax) * (plotBottom - plotTop);
                    PointF point = new PointF(x, y);
                    if (hasPrev) g.DrawLine(pen, prev, point);
                    prev = point;
                    hasPrev = true;
                    lastOk = point;
                    hasLastOk = true;
                }
                if (hasLastOk)
                {
                    float r = 3f * scale;
                    using (SolidBrush dot = new SolidBrush(color))
                    using (Pen ring = new Pen(DashboardPalette.Panel, 1.5f))
                    {
                        g.FillEllipse(dot, lastOk.X - r, lastOk.Y - r, r * 2f, r * 2f);
                        g.DrawEllipse(ring, lastOk.X - r - 1f, lastOk.Y - r - 1f, r * 2f + 2f, r * 2f + 2f);
                    }
                }
            }
        }

        void DrawHoverDot(Graphics g, LatencySample sample, LatencyMetric metric, Color color, Func<int, float> xAt, double axisMax, float plotTop, float plotBottom)
        {
            bool ok;
            double ms;
            LatencyMetrics.Read(sample, metric, out ok, out ms);
            if (!ok) return;
            float x = xAt(hoverIndex);
            float y = plotBottom - (float)(Math.Min(ms, axisMax) / axisMax) * (plotBottom - plotTop);
            float r = 4f * scale;
            using (SolidBrush dot = new SolidBrush(color))
            using (Pen ring = new Pen(DashboardPalette.Background, 1.5f))
            {
                g.FillEllipse(dot, x - r, y - r, r * 2f, r * 2f);
                g.DrawEllipse(ring, x - r - 1f, y - r - 1f, r * 2f + 2f, r * 2f + 2f);
            }
        }

        static double NiceAxisMax(double maxValue)
        {
            double[] candidates = { 100, 200, 300, 400, 500, 600, 800, 1000, 1200, 1600, 2000, 2400, 3000, 4000, 5000, 6000, 8000, 10000, 12000, 16000, 20000 };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (maxValue <= candidates[i]) return candidates[i];
            }
            return Math.Ceiling(maxValue / 5000.0) * 5000.0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { legendFont.Dispose(); } catch { }
                try { tickFont.Dispose(); } catch { }
                try { emptyFont.Dispose(); } catch { }
                try { tip.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    public sealed class DashboardForm : Form
    {
        readonly float scale;
        readonly ProxyOptions options;
        readonly Func<bool> managerRunning;
        readonly Func<bool> pacActive;
        readonly LatencyMonitor monitor;
        readonly System.Windows.Forms.Timer refreshTimer;
        readonly Label titleLabel;
        readonly Label subtitleLabel;
        readonly Label updatedLabel;
        readonly MetricCard proxyCard;
        readonly MetricCard warpCard;
        readonly MetricCard githubCard;
        readonly LatencyChart chart;
        readonly Panel separator;
        readonly Button exportButton;
        readonly Label exportStatusLabel;
        readonly Font titleFont;
        readonly Font subtitleFont;
        readonly Font smallFont;
        readonly Font statusFont;
        readonly Font buttonFont;

        DateTimeOffset lastShownSampleAt = DateTimeOffset.MinValue;
        bool lastShownRunning;
        bool lastShownPac;
        bool exporting;

        public DashboardForm(ProxyOptions options, Func<bool> managerRunning, Func<bool> pacActive, Icon appIcon)
        {
            this.options = options ?? new ProxyOptions();
            this.managerRunning = managerRunning ?? delegate { return false; };
            this.pacActive = pacActive ?? delegate { return false; };

            scale = DetectScale();
            Text = "GitHub-Control · 实时延迟看板";
            BackColor = DashboardPalette.Background;
            ForeColor = DashboardPalette.Text;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Microsoft YaHei UI", 9F * scale);
            ClientSize = new Size((int)S(1000), (int)S(660));
            MinimumSize = new Size((int)S(860) + 16, (int)S(580) + 39);
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            if (appIcon != null) Icon = (Icon)appIcon.Clone();

            titleFont = new Font("Microsoft YaHei UI", 18F * scale, FontStyle.Bold);
            subtitleFont = new Font("Microsoft YaHei UI", 9.5F * scale);
            smallFont = new Font("Microsoft YaHei UI", 9F * scale);
            statusFont = new Font("Microsoft YaHei UI", 8.5F * scale);
            buttonFont = new Font("Microsoft YaHei UI", 10F * scale, FontStyle.Bold);

            titleLabel = new Label();
            titleLabel.Text = "实时延迟看板";
            titleLabel.Font = titleFont;
            titleLabel.ForeColor = DashboardPalette.Text;
            titleLabel.AutoSize = true;
            titleLabel.BackColor = Color.Transparent;

            subtitleLabel = new Label();
            subtitleLabel.Text = "正在等待首次采样…";
            subtitleLabel.Font = subtitleFont;
            subtitleLabel.ForeColor = DashboardPalette.Muted;
            subtitleLabel.AutoSize = true;
            subtitleLabel.BackColor = Color.Transparent;

            updatedLabel = new Label();
            updatedLabel.Text = "更新于 —";
            updatedLabel.Font = smallFont;
            updatedLabel.ForeColor = DashboardPalette.Muted;
            updatedLabel.TextAlign = ContentAlignment.MiddleRight;
            updatedLabel.AutoSize = false;
            updatedLabel.BackColor = Color.Transparent;

            proxyCard = new MetricCard("本地代理", LatencyChart.ProxyColor, scale);
            warpCard = new MetricCard("WARP 隧道", LatencyChart.WarpColor, scale);
            githubCard = new MetricCard("GitHub 访问", LatencyChart.GitHubColor, scale);
            chart = new LatencyChart(scale);

            separator = new Panel();
            separator.BackColor = DashboardPalette.Border;

            exportButton = new Button();
            exportButton.Text = "一键诊断并导出";
            exportButton.FlatStyle = FlatStyle.Flat;
            exportButton.FlatAppearance.BorderSize = 0;
            exportButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(2, 132, 199);
            exportButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(3, 105, 161);
            exportButton.BackColor = Color.FromArgb(14, 165, 233);
            exportButton.ForeColor = Color.White;
            exportButton.Font = buttonFont;
            exportButton.Cursor = Cursors.Hand;
            exportButton.UseVisualStyleBackColor = false;
            exportButton.TabStop = false;
            exportButton.Click += OnExportClick;

            exportStatusLabel = new Label();
            exportStatusLabel.Text = "诊断包包含检查结果、实时延迟、最近日志与系统代理状态（自动脱敏）";
            exportStatusLabel.Font = statusFont;
            exportStatusLabel.ForeColor = DashboardPalette.Muted;
            exportStatusLabel.AutoEllipsis = true;
            exportStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            exportStatusLabel.BackColor = Color.Transparent;

            Controls.Add(titleLabel);
            Controls.Add(subtitleLabel);
            Controls.Add(updatedLabel);
            Controls.Add(proxyCard);
            Controls.Add(warpCard);
            Controls.Add(githubCard);
            Controls.Add(chart);
            Controls.Add(separator);
            Controls.Add(exportButton);
            Controls.Add(exportStatusLabel);

            monitor = new LatencyMonitor(this.options, this.managerRunning, this.pacActive,
                AppPaths.LatencyHistoryFile, LatencyMonitor.DefaultIntervalMs, LatencyMonitor.DefaultCapacity);
            refreshTimer = new System.Windows.Forms.Timer();
            refreshTimer.Interval = 500;
            refreshTimer.Tick += delegate { RefreshView(); };

            LayoutDashboard();
            RefreshView();
        }

        float S(float value) { return value * scale; }

        float DetectScale()
        {
            try
            {
                using (Graphics g = CreateGraphics())
                {
                    float s = g.DpiX / 96f;
                    if (s < 0.75f) s = 0.75f;
                    if (s > 3f) s = 3f;
                    return s;
                }
            }
            catch { return 1f; }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            try { monitor.Start(); } catch { }
            refreshTimer.Start();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (chart != null) LayoutDashboard();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { refreshTimer.Stop(); } catch { }
            try { monitor.Dispose(); } catch { }
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { if (refreshTimer != null) { refreshTimer.Stop(); refreshTimer.Dispose(); } } catch { }
                try { if (monitor != null) monitor.Dispose(); } catch { }
                try { if (titleFont != null) titleFont.Dispose(); } catch { }
                try { if (subtitleFont != null) subtitleFont.Dispose(); } catch { }
                try { if (smallFont != null) smallFont.Dispose(); } catch { }
                try { if (statusFont != null) statusFont.Dispose(); } catch { }
                try { if (buttonFont != null) buttonFont.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }

        void LayoutDashboard()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            int margin = (int)S(24);
            titleLabel.Location = new Point(margin + (int)S(4), (int)S(16));
            subtitleLabel.Location = new Point(margin + (int)S(5), (int)S(54));
            int updatedWidth = (int)S(380);
            updatedLabel.SetBounds(w - margin - updatedWidth, (int)S(30), updatedWidth, (int)S(24));

            int gap = (int)S(12);
            int cardWidth = (w - margin * 2 - gap * 2) / 3;
            int cardTop = (int)S(90);
            int cardHeight = (int)S(112);
            proxyCard.SetBounds(margin, cardTop, cardWidth, cardHeight);
            warpCard.SetBounds(margin + cardWidth + gap, cardTop, cardWidth, cardHeight);
            githubCard.SetBounds(margin + (cardWidth + gap) * 2, cardTop, cardWidth, cardHeight);

            int footerTop = h - (int)S(80);
            int chartTop = cardTop + cardHeight + (int)S(14);
            chart.SetBounds(margin, chartTop, w - margin * 2, Math.Max((int)S(160), footerTop - chartTop - (int)S(14)));
            separator.SetBounds(margin, footerTop - (int)S(8), w - margin * 2, 1);
            exportButton.SetBounds(margin, footerTop + (int)S(12), (int)S(190), (int)S(42));
            int statusLeft = margin + (int)S(190) + (int)S(16);
            exportStatusLabel.SetBounds(statusLeft, footerTop + (int)S(12), Math.Max(100, w - margin - statusLeft), (int)S(42));
        }

        void RefreshView()
        {
            List<LatencySample> samples = monitor.History.Snapshot();
            LatencySample latest = samples.Count > 0 ? samples[samples.Count - 1] : null;
            bool running = false, pac = false;
            try { running = managerRunning(); pac = pacActive(); }
            catch { }
            DateTimeOffset at = latest != null ? latest.At : DateTimeOffset.MinValue;
            if (at == lastShownSampleAt && running == lastShownRunning && pac == lastShownPac) return;
            lastShownSampleAt = at;
            lastShownRunning = running;
            lastShownPac = pac;

            chart.SetSamples(samples);
            UpdateCard(proxyCard, samples, latest, LatencyMetric.Proxy);
            UpdateCard(warpCard, samples, latest, LatencyMetric.Warp);
            UpdateCard(githubCard, samples, latest, LatencyMetric.GitHub);
            subtitleLabel.Text = LatencyPresentation.Headline(running, pac, latest, monitor.IntervalMs);
            subtitleLabel.ForeColor = !running ? DashboardPalette.Amber : (pac ? DashboardPalette.Muted : DashboardPalette.Amber);
            updatedLabel.Text = latest == null
                ? "更新于 —"
                : "更新于 " + latest.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    + " · 最近 " + samples.Count.ToString(CultureInfo.InvariantCulture) + " 次采样";
        }

        static void UpdateCard(MetricCard card, List<LatencySample> samples, LatencySample latest, LatencyMetric metric)
        {
            LatencyStats stats = LatencyStatsCalculator.Compute(samples, metric);
            card.ValueText = LatencyPresentation.ValueText(latest, metric);
            card.DetailText = LatencyPresentation.StatsText(stats);
            bool failed = false;
            if (latest != null && latest.ManagerRunning && !latest.Skipped)
            {
                bool ok;
                double ms;
                LatencyMetrics.Read(latest, metric, out ok, out ms);
                failed = !ok;
            }
            card.Alert = failed;
        }

        async void OnExportClick(object sender, EventArgs e)
        {
            if (exporting) return;
            exporting = true;
            exportButton.Enabled = false;
            exportButton.Text = "正在诊断…";
            exportStatusLabel.ForeColor = DashboardPalette.Muted;
            exportStatusLabel.Text = "正在执行实时探测并打包诊断信息…";
            try
            {
                DiagnosticExportResult result = null;
                await Task.Run(delegate { result = DiagnosticActions.RunOneClick(options); });
                exportStatusLabel.ForeColor = DashboardPalette.Green;
                exportStatusLabel.Text = "已导出：" + result.ZipPath;
                DiagnosticActions.RevealInExplorer(result.ZipPath);
                MessageBox.Show(this, result.Snapshot.Summary + "\r\n\r\n诊断包已导出，并已在资源管理器中选中：\r\n" + result.ZipPath,
                    "GitHub-Control 诊断完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                exportStatusLabel.ForeColor = DashboardPalette.Red;
                exportStatusLabel.Text = "诊断导出失败：" + ex.Message;
                MessageBox.Show(this, "诊断或导出失败：" + ex.Message, "GitHub-Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                exporting = false;
                if (!IsDisposed)
                {
                    exportButton.Enabled = true;
                    exportButton.Text = "一键诊断并导出";
                }
            }
        }
    }
}
