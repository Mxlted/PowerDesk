using System.Drawing;
using System.Windows.Forms;
using ResourceDictionary = System.Windows.ResourceDictionary;
using MediaColor = System.Windows.Media.Color;

namespace PowerDesk.Core.Theming;

/// <summary>Use the active WPF palette for the WinForms notification menu and its submenus.</summary>
internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    private readonly Color _text;

    private TrayMenuRenderer(Palette palette) : base(palette)
    {
        _text = palette.Text;
        RoundedEdges = false;
    }

    internal static void Apply(ToolStripDropDownMenu menu, ResourceDictionary resources)
    {
        var palette = new Palette(resources);
        var renderer = new TrayMenuRenderer(palette);
        ApplyTo(menu);

        void ApplyTo(ToolStripDropDownMenu list)
        {
            list.ShowImageMargin = false;
            list.BackColor = palette.ToolStripDropDownBackground;
            list.ForeColor = palette.Text;
            list.Renderer = renderer;
            foreach (var item in list.Items.OfType<ToolStripMenuItem>())
            {
                item.Padding = new Padding(6, 5, 6, 5);
                if (item.HasDropDownItems && item.DropDown is ToolStripDropDownMenu subMenu)
                    ApplyTo(subMenu);
            }
        }
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = _text;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        if (e.Item.Enabled) e.TextColor = _text;
        base.OnRenderItemText(e);
    }

    private sealed class Palette(ResourceDictionary resources) : ProfessionalColorTable
    {
        public Color Text { get; } = Read(resources, "TextPrimaryColor");
        public override Color ToolStripDropDownBackground { get; } = Read(resources, "SurfaceRaisedColor");
        public override Color MenuBorder { get; } = Read(resources, "BorderColor");
        public override Color MenuItemSelected { get; } = Read(resources, "AccentSoftColor");
        public override Color MenuItemBorder => MenuItemSelected;
        public override Color MenuItemSelectedGradientBegin => MenuItemSelected;
        public override Color MenuItemSelectedGradientEnd => MenuItemSelected;
        public override Color MenuItemPressedGradientBegin => MenuItemSelected;
        public override Color MenuItemPressedGradientMiddle => MenuItemSelected;
        public override Color MenuItemPressedGradientEnd => MenuItemSelected;
        public override Color SeparatorDark { get; } = Read(resources, "ControlBorderColor");
        public override Color SeparatorLight => ToolStripDropDownBackground;

        private static Color Read(ResourceDictionary resources, string key)
        {
            var color = (MediaColor)resources[key];
            return Color.FromArgb(color.A, color.R, color.G, color.B);
        }
    }
}
