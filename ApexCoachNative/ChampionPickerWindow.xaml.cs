using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ApexCoach.Services;

namespace ApexCoach;

public sealed class PickerChampItem
{
    public string ChampId { get; set; } = "";
    public string ChampName { get; set; } = "";
    public string RolesText { get; set; } = "";
    public string TierText { get; set; } = "A";
    public string TierBgHex { get; set; } = "#1B263B";
    public string TierFgHex { get; set; } = "#94A3B8";
    public string BorderHex { get; set; } = "#223452";
    public ImageSource? Icon { get; set; }
}

public partial class ChampionPickerWindow : Window
{
    private readonly DataDragonService _dd;
    private readonly CoachEngine _engine;
    private readonly List<PickerChampItem> _all = new();

    public string? SelectedChampionId { get; private set; }
    public bool WasCleared { get; private set; }

    public ChampionPickerWindow(
        DataDragonService dd,
        CoachEngine engine,
        LocalizationService i18n,
        string lang,
        string titleText,
        bool allowClear = true)
    {
        InitializeComponent();
        _dd = dd;
        _engine = engine;
        TitleLbl.Text = titleText;
        ClearBtn.Content = i18n.Tr(lang, "clear_slot");
        ClearBtn.Visibility = allowClear ? Visibility.Visible : Visibility.Collapsed;

        foreach (var cid in _dd.GetAllChampionIds())
        {
            var prof = _engine.GetProfile(cid);
            bool isSPlus = prof.Tier == "S+";
            bool isS = prof.Tier == "S";
            _all.Add(new PickerChampItem
            {
                ChampId = cid,
                ChampName = _dd.GetChampionName(cid),
                RolesText = string.Join(" / ", prof.Roles),
                TierText = isSPlus ? "★ S+" : prof.Tier,
                TierBgHex = isSPlus ? "#3D2B0D" : (isS ? "#08333D" : "#1B263B"),
                TierFgHex = isSPlus ? "#F5CE6B" : (isS ? "#00E5D1" : "#CBD5E1"),
                BorderHex = isSPlus ? "#D4A438" : "#223452",
                Icon = _dd.GetCachedIcon("champion", cid),
            });
        }
        ChampsList.ItemsSource = _all.Take(50).ToList();
        Loaded += (_, _) => SearchBox.Focus();
    }

    private void Header_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = SearchBox.Text.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q))
        {
            ChampsList.ItemsSource = _all.Take(50).ToList();
            return;
        }
        ChampsList.ItemsSource = _all
            .Where(x => x.ChampName.ToLowerInvariant().Contains(q) || x.ChampId.ToLowerInvariant().Contains(q))
            .Take(50)
            .ToList();
    }

    private void ChampItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cid)
        {
            SelectedChampionId = cid;
            DialogResult = true;
            Close();
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SelectedChampionId = null;
        WasCleared = true;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
