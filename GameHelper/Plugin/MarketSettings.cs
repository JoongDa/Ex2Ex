using ImGuiNET;
using MarketData;

namespace GameHelper.Plugin;

public static class MarketSettings
{
    private static string custom = string.Empty;

    public static void Draw()
    {
        Market.Initialize();
        Market.Tick();
        var zh = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        var auto = zh ? "自动（当前赛季）" : "Auto (current league)";
        ImGui.TextDisabled(zh ? "所有查价插件共用此设置" : "Shared by all pricing plugins");
        if (ImGui.BeginCombo(zh ? "赛季" : "League", Market.Automatic ? $"{auto} - {Market.League}" : Market.League))
        {
            if (ImGui.Selectable(auto, Market.Automatic)) Market.Select(null, Market.Source, Market.RefreshMinutes);
            foreach (var name in NinjaLeagues.ComboItems(Market.League))
            {
                if (ImGui.Selectable(name, !Market.Automatic && Market.League == name))
                    Market.Select(name, Market.Source, Market.RefreshMinutes);
            }
            ImGui.EndCombo();
        }
        if (ImGui.InputText(zh ? "自定义赛季（回车确认）" : "Custom league (Enter)", ref custom, 64, ImGuiInputTextFlags.EnterReturnsTrue)
            && !string.IsNullOrWhiteSpace(custom))
            Market.Select(custom, Market.Source, Market.RefreshMinutes);
        if (ImGui.Button(zh ? "刷新赛季列表" : "Refresh league list")) NinjaLeagues.StartRefresh();
        var selected = Market.Automatic ? null : Market.League;
        if (ImGui.RadioButton("poe2scout", Market.Source == Market.SourcePoe2Scout))
            Market.Select(selected, Market.SourcePoe2Scout, Market.RefreshMinutes);
        ImGui.SameLine();
        if (ImGui.RadioButton("poe.ninja", Market.Source == Market.SourcePoeNinja))
            Market.Select(selected, Market.SourcePoeNinja, Market.RefreshMinutes);
        var minutes = Market.RefreshMinutes;
        if (ImGui.SliderInt(zh ? "刷新间隔（分钟）" : "Refresh interval (min)", ref minutes, 1, 120))
            Market.Select(selected, Market.Source, minutes);
    }
}
