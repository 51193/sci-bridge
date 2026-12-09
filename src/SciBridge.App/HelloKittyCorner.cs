using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace SciBridge.App;

/// <summary>
/// The tiny corner easter egg: the supplied Hello Kitty artwork is shown as a
/// grayscale icon while inactive and as the original colour image when active.
/// Left click toggles; right click opens a mini menu.
/// </summary>
internal sealed class HelloKittyCorner : Control
{
    /// <summary>Dark, saturated colours that stay readable on the light UI.</summary>
    public static readonly Color[] TextColors =
    {
        Color.FromArgb(178, 28, 52),
        Color.FromArgb(22, 76, 156),
        Color.FromArgb(108, 30, 132),
        Color.FromArgb(0, 102, 86),
        Color.FromArgb(156, 68, 0),
        Color.FromArgb(62, 46, 150),
        Color.FromArgb(0, 92, 132),
        Color.FromArgb(128, 22, 76),
        Color.FromArgb(82, 68, 18),
        Color.FromArgb(34, 92, 50),
    };

    private static readonly Image? Artwork = LoadArtwork();
    private static readonly ColorMatrix Grayscale = new(new[]
    {
        new[] { 0.299f, 0.299f, 0.299f, 0f, 0f },
        new[] { 0.587f, 0.587f, 0.587f, 0f, 0f },
        new[] { 0.114f, 0.114f, 0.114f, 0f, 0f },
        new[] { 0f, 0f, 0f, 1f, 0f },
        new[] { 0f, 0f, 0f, 0f, 1f },
    });

    public event EventHandler? ToggleRequested;

    private bool _party;
    private bool _hover;

    public HelloKittyCorner()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        BackColor = SystemColors.Control;
        Size = new Size(64, 64);
        Cursor = Cursors.Hand;
        TabStop = true;
        AccessibleName = "Hello Kitty 小菜单";
        AccessibleDescription = "点一下显示彩色并切换文字随机颜色；再点恢复。右键打开小菜单。";
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Party
    {
        get => _party;
        set
        {
            if (_party == value) return;
            _party = value;
            Invalidate();
        }
    }

    private static Image? LoadArtwork()
    {
        try
        {
            using var stream = typeof(HelloKittyCorner).Assembly
                .GetManifestResourceStream("SciBridge.HelloKitty.png");
            if (stream is null) return null;
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch
        {
            return null;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            ToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            ToggleRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(BackColor);

        // A white badge keeps the artwork's white background from looking like
        // a floating rectangle on the light form.
        var badge = new Rectangle(2, 2, Width - 5, Height - 5);
        using var white = new SolidBrush(Color.White);
        g.FillEllipse(white, badge);

        if (Artwork is null)
        {
            using var fallback = new SolidBrush(Color.FromArgb(58, 52, 58));
            g.FillEllipse(fallback, 10, 18, 44, 36);
        }
        else
        {
            var maxWidth = Width - 10;
            var maxHeight = Height - 10;
            var scale = Math.Min(maxWidth / (float)Artwork.Width, maxHeight / (float)Artwork.Height);
            var w = Math.Max(1, (int)Math.Round(Artwork.Width * scale));
            var h = Math.Max(1, (int)Math.Round(Artwork.Height * scale));
            var dest = new Rectangle((Width - w) / 2, (Height - h) / 2, w, h);

            using var clip = new GraphicsPath();
            clip.AddEllipse(badge);
            var oldClip = g.Clip;
            g.SetClip(clip, CombineMode.Intersect);

            if (_party)
            {
                g.DrawImage(Artwork, dest);
            }
            else
            {
                using var attributes = new ImageAttributes();
                attributes.SetColorMatrix(Grayscale);
                g.DrawImage(Artwork, dest, 0, 0, Artwork.Width, Artwork.Height,
                    GraphicsUnit.Pixel, attributes);
            }

            g.Clip = oldClip;
        }

        var accent = _party ? Color.FromArgb(224, 62, 98) : Color.FromArgb(105, 100, 105);
        using var border = new Pen(Color.FromArgb(_party ? 210 : 90, accent), _party ? 1.5f : 1f);
        g.DrawEllipse(border, badge);

        if (_party)
        {
            using var glow = new Pen(Color.FromArgb(35, 224, 62, 98), 3f);
            g.DrawEllipse(glow, 1, 1, Width - 3, Height - 3);
        }

        // Tiny menu affordance: right click opens the mini menu.
        using var menuDot = new SolidBrush(Color.FromArgb(_party ? 180 : 110, accent));
        g.FillEllipse(menuDot, 49, 57, 2.2f, 2.2f);
        g.FillEllipse(menuDot, 54, 57, 2.2f, 2.2f);
        g.FillEllipse(menuDot, 59, 57, 2.2f, 2.2f);

        if (_hover || Focused)
        {
            using var ring = new Pen(Color.FromArgb(130, accent), 1f) { DashStyle = DashStyle.Dot };
            g.DrawEllipse(ring, 0, 0, Width - 3, Height - 3);
        }
    }
}
