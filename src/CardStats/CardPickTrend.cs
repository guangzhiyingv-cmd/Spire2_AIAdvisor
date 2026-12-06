using Godot;
using static AlphaDefectAdvisor.CardPickMenu;

namespace AlphaDefectAdvisor;

internal sealed partial class CardPickTrend : Control
{
    internal const string NodeName = "AdvisorPickTrend";
    private readonly StyleBoxFlat frame = new() {
        BgColor = new("182021"), BorderColor = new("766246"),
        ShadowColor = new("00000060"), ShadowSize = 4
    };
    private static readonly Color Gold = new("e5c67f"), Ink = new("c8d1cb"),
        Grid = new("394545"), Curve = new("f1c576");
    private float?[] rates = [];

    public CardPickTrend()
    {
        Name = NodeName;
        TextureFilter = TextureFilterEnum.Linear;
        MouseFilter = MouseFilterEnum.Ignore;
        frame.SetCornerRadiusAll(10);
        frame.SetBorderWidthAll(1);
        Draw += DrawChart;
        Resized += QueueRedraw;
    }

    internal void SetCard(PickCharacter? character, string id)
    {
        var floors = character?.Floors ?? [];
        int last = CardPickScreen.LastFloor(character);
        var offered = new long[last + 1];
        var picked = new long[last + 1];
        foreach (var floor in floors) {
            foreach (var card in floor.Cards) {
                if (card.Id != id) continue;
                offered[floor.Floor] += card.Offered;
                picked[floor.Floor] += card.Picked;
            }
        }
        rates = new float?[last + 1];
        for (int floor = 1; floor <= last; floor++)
            if (offered[floor] > 0) rates[floor] = (float)picked[floor] / offered[floor];
        QueueRedraw();
    }

    private void DrawChart()
    {
        if (Size.X <= 0 || Size.Y <= 0 || rates.Length < 2) return;
        // The inspector uses the game's scaled canvas. Keep the type and strokes
        // proportional to the panel when the viewport's aspect ratio changes.
        float scale = Math.Min(Size.X / 490, Size.Y / 350);
        DrawSetTransform(Vector2.Zero, 0, Vector2.One * scale);
        var size = Size / scale;
        var font = GetThemeFont("font");
        var numbers = CardDigits.Mixed(font);
        DrawStyleBox(frame, new Rect2(Vector2.Zero, size));
        DrawString(font, new(21, 41), LocalText("逐层选取率","逐層選取率","Pick rate by floor"),
            fontSize: 27, modulate: Gold);
        DrawLine(new(20,57), new(size.X-20,57), new Color("786547"), 1);

        float left = 68, right = size.X - 27, top = 81, bottom = size.Y - 67;
        for (int percent = 0; percent <= 100; percent += 25) {
            float y = Mathf.Lerp(bottom, top, percent / 100f);
            DrawLine(new(left,y), new(right,y), Grid, 1);
            DrawString(numbers, new(4,y + 6), $"{percent}%", HorizontalAlignment.Right, left - 15, 17, Ink);
        }
        DrawLine(new(left,top), new(left,bottom), Grid, 1);
        int last = rates.Length - 1;
        float X(int floor) => Mathf.Lerp(left, right, (floor - 1f) / (last - 1));
        void Tick(int floor) {
            float x = X(floor);
            DrawLine(new(x,bottom), new(x,bottom+5), Ink, 1);
            DrawString(numbers, new(x-24,bottom+25), floor.ToString(), HorizontalAlignment.Center, 48, 17, Ink);
        }
        Tick(1);
        for (int floor = 10; floor < last - 3; floor += 10) Tick(floor);
        Tick(last);
        DrawString(font, new(left,size.Y-14), LocalText("层数","層數","Floor"),
            HorizontalAlignment.Center, right-left, 19, Ink);

        Vector2? previous = null;
        bool hasOffers = false;
        for (int floor = 1; floor <= last; floor++) {
            if (rates[floor] is not float rate) { previous = null; continue; }
            var point = new Vector2(X(floor), Mathf.Lerp(bottom, top, rate));
            if (previous is { } start) DrawLine(start, point, Curve, 2.4f, true);
            DrawCircle(point, 2.6f, Curve, true, -1, true);
            previous = point;
            hasOffers = true;
        }
        if (!hasOffers)
            DrawString(font, new(left,(top+bottom)/2+7), LocalText("暂无出现记录","暫無出現紀錄","No recorded offers"),
                HorizontalAlignment.Center, right-left, 20, Ink);
    }
}
