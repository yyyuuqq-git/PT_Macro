namespace PT_Macro;

public sealed class RegionSelectorForm : Form
{
    private Point _startPoint;
    private Rectangle _currentSelection;
    private bool _isDragging;

    public Rectangle SelectedScreenRegion { get; private set; }

    public RegionSelectorForm()
    {
        Rectangle virtualScreen = SystemInformation.VirtualScreen;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = virtualScreen;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.Black;
        Opacity = 0.45;
        Cursor = Cursors.Cross;
        KeyPreview = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            _isDragging = true;
            _startPoint = e.Location;
            _currentSelection = new Rectangle(e.Location, Size.Empty);
            Invalidate();
        }
        else if (e.Button == MouseButtons.Right)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging) return;

        int x = Math.Min(_startPoint.X, e.X);
        int y = Math.Min(_startPoint.Y, e.Y);
        int w = Math.Abs(_startPoint.X - e.X);
        int h = Math.Abs(_startPoint.Y - e.Y);

        _currentSelection = new Rectangle(x, y, w, h);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_isDragging || e.Button != MouseButtons.Left) return;

        _isDragging = false;
        if (_currentSelection.Width >= 25 && _currentSelection.Height >= 25)
        {
            // Convert client coordinates back to virtual screen coordinates
            SelectedScreenRegion = new Rectangle(
                Bounds.Left + _currentSelection.Left,
                Bounds.Top + _currentSelection.Top,
                _currentSelection.Width,
                _currentSelection.Height);
            DialogResult = DialogResult.OK;
            Close();
        }
        else
        {
            _currentSelection = Rectangle.Empty;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;

        string guide = "드래그하여 글자('원', '얼', '특')가 나타나는 게임 화면 영역을 지정하세요  |  취소: ESC 또는 우클릭";
        using var font = new Font("맑은 고딕", 13f, FontStyle.Bold);
        SizeF textSize = g.MeasureString(guide, font);
        RectangleF banner = new(
            (Width - textSize.Width) / 2f - 18f,
            28f,
            textSize.Width + 36f,
            textSize.Height + 16f);

        using var bannerBrush = new SolidBrush(Color.FromArgb(220, 20, 25, 35));
        using var borderPen = new Pen(Color.Cyan, 2f);
        g.FillRectangle(bannerBrush, banner);
        g.DrawRectangle(borderPen, banner.X, banner.Y, banner.Width, banner.Height);
        g.DrawString(guide, font, Brushes.White, banner.X + 18f, banner.Y + 8f);

        if (_currentSelection.Width > 0 && _currentSelection.Height > 0)
        {
            using var fillBrush = new SolidBrush(Color.FromArgb(70, 0, 220, 255));
            using var selPen = new Pen(Color.Lime, 2.5f);
            g.FillRectangle(fillBrush, _currentSelection);
            g.DrawRectangle(selPen, _currentSelection);

            int scrX = Bounds.Left + _currentSelection.Left;
            int scrY = Bounds.Top + _currentSelection.Top;
            string coordText = $"X:{scrX}, Y:{scrY}  ({_currentSelection.Width} x {_currentSelection.Height})";
            using var smallFont = new Font("맑은 고딕", 10f, FontStyle.Bold);
            SizeF cs = g.MeasureString(coordText, smallFont);
            float labelY = Math.Max(4f, _currentSelection.Top - cs.Height - 6f);
            g.FillRectangle(bannerBrush, _currentSelection.Left, labelY, cs.Width + 12f, cs.Height + 4f);
            g.DrawString(coordText, smallFont, Brushes.Yellow, _currentSelection.Left + 6f, labelY + 2f);
        }
    }
}
