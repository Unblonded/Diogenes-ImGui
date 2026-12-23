using System.Numerics;
using ImGuiNET;

namespace Diogenes.UI
{
    // Graphite workshop-tool look with one calm blue accent, so the status colors are what stands out.
    // There is a light version for reading the screen outdoors.
    public static class Theme
    {
        public static bool IsLight { get; private set; }

        public static Vector4 Accent, Accent2, Good, Warn, Bad, Dim, Modified;
        public static Vector4 Bg, Panel, Card, CardHover, Border, Track, Text;
        static Vector4 Field, FieldHover, FieldActive, ButtonColor, ButtonHover, Grab, GrabHover, RowAlt;

        static void PickColors(bool light)
        {
            IsLight = light;
            Accent = light ? Rgb(0x0B, 0x66, 0xC3) : Rgb(0x4C, 0xA6, 0xFF);
            Accent2 = light ? Rgb(0x6B, 0x4B, 0xC8) : Rgb(0xA7, 0x8B, 0xFA);
            Good = light ? Rgb(0x15, 0x80, 0x4A) : Rgb(0x45, 0xC9, 0x8A);
            Warn = light ? Rgb(0xA8, 0x60, 0x00) : Rgb(0xF2, 0xB3, 0x3D);
            Bad = light ? Rgb(0xC6, 0x28, 0x28) : Rgb(0xF7, 0x64, 0x64);
            Dim = light ? Rgb(0x5C, 0x66, 0x73) : Rgb(0x8E, 0x98, 0xA6);
            Modified = light ? Rgb(0xB4, 0x4C, 0x00) : Rgb(0xFF, 0x94, 0x4D);

            Bg = light ? Rgb(0xF1, 0xF3, 0xF6) : Rgb(0x0F, 0x11, 0x14);
            Panel = light ? Rgb(0xE7, 0xEA, 0xEF) : Rgb(0x14, 0x17, 0x1B);
            Card = light ? Rgb(0xFF, 0xFF, 0xFF) : Rgb(0x1A, 0x1E, 0x23);
            CardHover = light ? Rgb(0xF6, 0xF8, 0xFB) : Rgb(0x20, 0x25, 0x2B);
            Border = light ? Rgb(0xD3, 0xD9, 0xE1) : Rgb(0x2A, 0x30, 0x38);
            Track = light ? Rgb(0xDF, 0xE4, 0xEA) : Rgb(0x2A, 0x30, 0x38);
            Text = light ? Rgb(0x17, 0x1C, 0x22) : Rgb(0xEC, 0xEF, 0xF3);

            Field = light ? Rgb(0xFF, 0xFF, 0xFF) : Rgb(0x22, 0x27, 0x2E);
            FieldHover = light ? Rgb(0xF3, 0xF7, 0xFC) : Rgb(0x2A, 0x30, 0x38);
            FieldActive = light ? Rgb(0xE8, 0xF1, 0xFB) : Rgb(0x31, 0x38, 0x42);
            ButtonColor = light ? Rgb(0xE1, 0xE6, 0xEC) : Rgb(0x26, 0x2B, 0x33);
            ButtonHover = light ? Rgb(0xD3, 0xDA, 0xE3) : Rgb(0x32, 0x39, 0x43);
            Grab = light ? Rgb(0xC2, 0xCA, 0xD4) : Rgb(0x38, 0x40, 0x4A);
            GrabHover = light ? Rgb(0xA9, 0xB3, 0xBF) : Rgb(0x48, 0x52, 0x5E);
            RowAlt = light ? new Vector4(0, 0, 0, 0.025f) : new Vector4(1, 1, 1, 0.022f);
        }

        static Vector4 Rgb(int r, int g, int b, float a = 1f) => new Vector4(r / 255f, g / 255f, b / 255f, a);

        public static Vector4 WithAlpha(Vector4 c, float a) => new Vector4(c.X, c.Y, c.Z, a);

        public static uint U32(Vector4 c) => ImGui.ColorConvertFloat4ToU32(c);

        // once at startup: spacing and shapes
        public static void ApplySizes()
        {
            var style = ImGui.GetStyle();
            style.WindowRounding = 0;
            style.ChildRounding = 8;
            style.FrameRounding = 6;
            style.PopupRounding = 8;
            style.GrabRounding = 5;
            style.TabRounding = 6;
            style.ScrollbarRounding = 8;
            style.WindowBorderSize = 0;
            style.ChildBorderSize = 1;
            style.PopupBorderSize = 1;
            style.FrameBorderSize = 0;
            style.TabBorderSize = 0;
            style.TabBarBorderSize = 1;
            style.FramePadding = new Vector2(12, 7);
            style.ItemSpacing = new Vector2(10, 8);
            style.ItemInnerSpacing = new Vector2(8, 6);
            style.CellPadding = new Vector2(8, 6);
            style.WindowPadding = new Vector2(16, 14);
            style.ScrollbarSize = 10;
            style.GrabMinSize = 12;
            style.SelectableTextAlign = new Vector2(0, 0.5f);

            // spacing, rounding and scrollbars grow with the screen like the font does
            style.ScaleAllSizes(Widgets.UiScale);
        }

        // whenever the light / dark setting changes
        public static void ApplyColors(bool light)
        {
            PickColors(light);
            // white fields on white cards need an outline
            ImGui.GetStyle().FrameBorderSize = light ? 1 : 0;
            if (light)
            {
                ImGui.StyleColorsLight();
            }
            else
            {
                ImGui.StyleColorsDark();
            }
            var c = ImGui.GetStyle().Colors;
            c[(int)ImGuiCol.Text] = Text;
            c[(int)ImGuiCol.TextDisabled] = Dim;
            c[(int)ImGuiCol.WindowBg] = Bg;
            c[(int)ImGuiCol.ChildBg] = Panel;
            c[(int)ImGuiCol.PopupBg] = WithAlpha(Card, 0.98f);
            c[(int)ImGuiCol.Border] = Border;
            c[(int)ImGuiCol.BorderShadow] = Vector4.Zero;
            c[(int)ImGuiCol.FrameBg] = Field;
            c[(int)ImGuiCol.FrameBgHovered] = FieldHover;
            c[(int)ImGuiCol.FrameBgActive] = FieldActive;
            c[(int)ImGuiCol.TitleBg] = Panel;
            c[(int)ImGuiCol.TitleBgActive] = Panel;
            c[(int)ImGuiCol.MenuBarBg] = Panel;
            c[(int)ImGuiCol.ScrollbarBg] = Vector4.Zero;
            c[(int)ImGuiCol.ScrollbarGrab] = Grab;
            c[(int)ImGuiCol.ScrollbarGrabHovered] = GrabHover;
            c[(int)ImGuiCol.ScrollbarGrabActive] = Accent;
            c[(int)ImGuiCol.CheckMark] = Accent;
            c[(int)ImGuiCol.SliderGrab] = Accent;
            c[(int)ImGuiCol.SliderGrabActive] = Text;
            c[(int)ImGuiCol.Button] = ButtonColor;
            c[(int)ImGuiCol.ButtonHovered] = ButtonHover;
            c[(int)ImGuiCol.ButtonActive] = WithAlpha(Accent, 0.55f);
            c[(int)ImGuiCol.Header] = WithAlpha(Accent, 0.16f);
            c[(int)ImGuiCol.HeaderHovered] = WithAlpha(Accent, 0.24f);
            c[(int)ImGuiCol.HeaderActive] = WithAlpha(Accent, 0.34f);
            c[(int)ImGuiCol.Separator] = Border;
            c[(int)ImGuiCol.SeparatorHovered] = WithAlpha(Accent, 0.6f);
            c[(int)ImGuiCol.SeparatorActive] = Accent;
            c[(int)ImGuiCol.ResizeGrip] = Vector4.Zero;
            c[(int)ImGuiCol.ResizeGripHovered] = WithAlpha(Accent, 0.5f);
            c[(int)ImGuiCol.ResizeGripActive] = Accent;
            c[(int)ImGuiCol.Tab] = Vector4.Zero;
            c[(int)ImGuiCol.TabHovered] = WithAlpha(Accent, 0.18f);
            c[(int)ImGuiCol.TabActive] = WithAlpha(Accent, 0.20f);
            c[(int)ImGuiCol.TabUnfocused] = Vector4.Zero;
            c[(int)ImGuiCol.TabUnfocusedActive] = WithAlpha(Accent, 0.14f);
            c[(int)ImGuiCol.PlotLines] = Accent;
            c[(int)ImGuiCol.PlotHistogram] = Accent;
            c[(int)ImGuiCol.TableHeaderBg] = Panel;
            c[(int)ImGuiCol.TableBorderStrong] = Border;
            c[(int)ImGuiCol.TableBorderLight] = WithAlpha(Border, 0.6f);
            c[(int)ImGuiCol.TableRowBg] = Vector4.Zero;
            c[(int)ImGuiCol.TableRowBgAlt] = RowAlt;
            c[(int)ImGuiCol.TextSelectedBg] = WithAlpha(Accent, 0.30f);
            c[(int)ImGuiCol.NavHighlight] = Accent;
            c[(int)ImGuiCol.ModalWindowDimBg] = new Vector4(0, 0, 0, light ? 0.35f : 0.6f);
        }
    }
}
