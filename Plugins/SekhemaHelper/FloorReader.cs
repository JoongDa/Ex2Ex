using GameHelper.Plugin.Trial;
namespace SekhemaHelper
{
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Text;
    internal static class PlotOverlay
    {
        private const float LargeMapXBias = 0.6f;
        private const float LargeMapYBias = 0.3f;
        private const float LargeMapScaleBaseline = 0.187812f;
        private static readonly double CameraAngle = 38.7 * Math.PI / 180;
        public static void Draw(SekhemaHelperSettings settings)
        {
            if (settings == null || !settings.DebugEnable || !settings.DebugDrawFloorPlots)
                return;
            try { DrawInner(settings); }
            catch { /* never bubble a draw exception into the host */ }
        }

        private static void DrawInner(SekhemaHelperSettings settings)
        {
            var gameUi = Core.States.InGameStateObject.GameUi;
            var largeMap = gameUi?.LargeMap;
            if (largeMap == null || !largeMap.IsVisible || gameUi.WorldMapPanel.IsVisible)
                return;

            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area?.Player == null || !area.Player.TryGetComponent<Render>(out var playerRender))
                return;
            var player = new Vector2(playerRender.GridPosition.X, playerRender.GridPosition.Y);

            var floor = FloorReader.Read();
            if (!floor.IsValid)
                return;

            var baseRes = GameOffsets.Objects.UiElement.UiElementBaseFuncs.BaseResolution;
            double baseDiag = Math.Sqrt(((double)baseRes.X * baseRes.X) + ((double)baseRes.Y * baseRes.Y));
            double diag = baseDiag * largeMap.Size.Y / baseRes.Y;
            if (diag <= 0)
                return;
            float scale = largeMap.Zoom * LargeMapScaleBaseline;
            if (scale <= 0)
                return;
            float mapScale = 240f / scale;
            float cos = (float)(diag * Math.Cos(CameraAngle) / mapScale);
            float sin = (float)(diag * Math.Sin(CameraAngle) / mapScale);
            var center = largeMap.Center + largeMap.Shift + largeMap.DefaultShift;
            center.X += LargeMapXBias;
            center.Y += LargeMapYBias;

            Vector2 Project(Vector2 grid)
            {
                var d = grid - player;
                return center + new Vector2((d.X - d.Y) * cos, -(d.X + d.Y) * sin);
            }

            var dl = ImGui.GetForegroundDrawList();
            uint roomColor = ImGuiHelper.Color(new Vector4(0.35f, 0.75f, 1f, 0.95f));
            uint airlockColor = ImGuiHelper.Color(new Vector4(1f, 0.85f, 0.2f, 0.95f));
            uint bossColor = ImGuiHelper.Color(new Vector4(1f, 0.35f, 0.35f, 0.95f));
            uint labelBg = ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.7f));
            uint labelFg = ImGuiHelper.Color(new Vector4(1f, 1f, 1f, 1f));
            var font = ImGui.GetFont();
            float fontPx = ImGui.GetFontSize();

            foreach (var r in floor.Rooms)
            {
                var at = Project(r.CenterGrid);
                uint col = r.IsAirlock ? airlockColor
                    : r.TypeToken.Equals("Boss", StringComparison.OrdinalIgnoreCase) ? bossColor
                    : roomColor;
                dl.AddCircleFilled(at, 7f, col, 20);
                dl.AddCircle(at, 7f, labelFg, 20, 1.5f);

                string text = string.IsNullOrEmpty(r.Label) ? $"#{r.RecordIndex}" : r.Label;
                var ts = ImGui.CalcTextSize(text);
                var tp = new Vector2(at.X - (ts.X * 0.5f), at.Y - 10f - ts.Y);
                var pad = new Vector2(3f, 1f);
                dl.AddRectFilled(tp - pad, tp + ts + pad, labelBg, 2f);
                dl.AddText(font, fontPx, tp, labelFg, text);
            }
        }

        // Dumps the whole floor + raw door-vector bytes to config\sekhema_floor_dump.txt so the door
    }
}
