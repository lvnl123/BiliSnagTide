using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using WpfComboBoxItem = System.Windows.Controls.ComboBoxItem;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;
using WpfStackPanel = System.Windows.Controls.StackPanel;

namespace BiliLiveManager;

public partial class MainWindow
{
    private readonly DispatcherTimer _accountStatusTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly Dictionary<string, LineHealth> _lineHealth = new(StringComparer.Ordinal);
    private bool _accountDialogOpen;
    private bool _groupUpdating;
    private DateTimeOffset? _accountCheckedAt;

    private sealed class LineHealth
    {
        public int Tests;
        public int Successes;
        public DateTimeOffset Last;
    }

    private void InitializeV470(bool safeMode)
    {
        _settings.PreferredCdns ??= new();
        _settings.FavoriteGroups ??= new();
        _settings.FavoriteGroups = _settings.FavoriteGroups.Where(x => !string.IsNullOrWhiteSpace(x) && x != "未分组" && x != "全部收藏").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var f in _favorites)
        {
            f.GroupName ??= "";
            if (f.GroupName.Length > 0 && !_settings.FavoriteGroups.Contains(f.GroupName))
                _settings.FavoriteGroups.Add(f.GroupName);
        }
        CollectionViewSource.GetDefaultView(FavoriteGrid.ItemsSource).Filter = FavoriteMatches;
        RefreshFavoriteGroups();
        _accountStatusTimer.Tick += async (_, _) => await ValidateAccountStatusAsync(false);
        if (!safeMode) _accountStatusTimer.Start();
    }

    private string PreferredHost(string roomId) =>
        _settings.PreferredCdns.TryGetValue(roomId, out var host) ? host : "";

    private bool IsPreferred(StreamEntry entry) =>
        _current != null && string.Equals(PreferredHost(_current.RoomId), entry.Host, StringComparison.OrdinalIgnoreCase);

    private static bool IsUsableUrl(StreamEntry entry) =>
        Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "https" || uri.Scheme == "http") &&
        (entry.ExpiresAt == null || entry.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(10));

    private static bool SameSpec(StreamEntry a, StreamEntry b) =>
        a.Quality == b.Quality && a.Format == b.Format && a.Codec == b.Codec;

    private string HealthKey(StreamEntry entry) =>
        (_current?.RoomId ?? "") + "|" + QualityMatrixTools.StreamIdentity(entry);

    private void DecorateLine(StreamEntry entry)
    {
        entry.PreferredLabel = IsPreferred(entry) ? "★ 首选" : "";
        entry.HealthLabel = "—"; entry.LastProbeLabel = "—";
        if (_lineHealth.TryGetValue(HealthKey(entry), out var health))
        {
            entry.HealthLabel = $"{health.Successes}/{health.Tests} · {(100.0 * health.Successes / health.Tests):0}%";
            entry.LastProbeLabel = health.Last.ToLocalTime().ToString("HH:mm:ss");
        }
    }

    private void RecordLineProbe(StreamEntry entry, ProbeResult result)
    {
        var key = HealthKey(entry);
        if (!_lineHealth.TryGetValue(key, out var health))
        {
            if (_lineHealth.Count >= 2000) _lineHealth.Remove(_lineHealth.OrderBy(x => x.Value.Last).First().Key);
            _lineHealth[key] = health = new LineHealth();
        }
        health.Tests++;
        if (result.Reachable) health.Successes++;
        health.Last = DateTimeOffset.UtcNow;
        entry.HttpReachable = result.Reachable;
        entry.HttpStatus = result.HttpCode;
        entry.LatencyMs = result.LatencyMs;
        entry.SampleKbps = result.SampleKbps;
        entry.TestStatus = result.Status;
        DecorateLine(entry);
    }

    private void PreferLine_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || SelectedStream() is not StreamEntry entry) { SetStatus("请先选择直播线路。"); return; }
        _settings.PreferredCdns[_current.RoomId] = entry.Host;
        SaveData();
        ApplyFilters();
        SetStatus("已为该直播间记住首选 CDN：" + entry.Host);
    }

    private void ClearPreferredLine_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        _settings.PreferredCdns.Remove(_current.RoomId);
        SaveData();
        ApplyFilters();
        SetStatus("已取消该直播间的首选 CDN。");
    }

    private StreamEntry? RecommendLine(StreamEntry reference, IEnumerable<StreamEntry> entries)
    {
        return entries.Where(x => SameSpec(reference, x) && IsUsableUrl(x) && x.HttpReachable)
            .OrderByDescending(IsPreferred)
            .ThenByDescending(x => _lineHealth.TryGetValue(HealthKey(x), out var h) ? (double)h.Successes / h.Tests : 0)
            .ThenBy(x => x.LatencyMs ?? double.MaxValue)
            .ThenByDescending(x => x.SampleKbps ?? 0)
            .FirstOrDefault();
    }

    private async void DetectRecommend_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedStream() is not StreamEntry reference) { SetStatus("请先选择画质和线路。"); return; }
        await RunOperationAsync("检测同规格候选线路…", async ct =>
        {
            var entries = _all.Where(x => SameSpec(reference, x) && IsUsableUrl(x))
                .OrderByDescending(IsPreferred).Take(12).ToList();
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                await TestEntryAsync(entry, ct);
            }
            var best = RecommendLine(reference, entries);
            if (best == null) { SetStatus("没有检测到可达的同规格线路；未删除原列表。"); return; }
            StreamGrid.SelectedItem = best;
            StreamGrid.ScrollIntoView(best);
            SetStatus("已推荐同画质、格式和编码的线路；HTTP 可达不代表解码成功。");
        });
    }

    private async Task<List<StreamEntry>> RefreshSpecAsync(string room, StreamEntry reference, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var entries = (await _api.GetStreamsAsync(room, reference.Quality, timeout.Token))
                    .Where(x => SameSpec(reference, x) && IsUsableUrl(x)).ToList();
                if (entries.Count > 0) return entries;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { AppLog.Write("同规格线路刷新失败", new Exception(ex.GetType().Name)); }
            if (attempt == 0) await Task.Delay(600, ct);
        }
        return new();
    }

    private List<StreamEntry> RankOperationLines(string room, StreamEntry reference, IEnumerable<StreamEntry> entries)
    {
        return QualityMatrixTools.DistinctStreams(entries)
            .Where(x => SameSpec(reference, x) && IsUsableUrl(x))
            .OrderByDescending(x => QualityMatrixTools.StreamIdentity(x) == QualityMatrixTools.StreamIdentity(reference))
            .ThenByDescending(x => string.Equals(x.Host, PreferredHost(room), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.HttpReachable)
            .ThenBy(x => x.LatencyMs ?? double.MaxValue).ToList();
    }

    private List<StreamEntry> CachedSpec(string room, StreamEntry reference)
    {
        // No expired or unknown-expiry old URLs are used as automatic fallback.
        if (_current?.RoomId != room) return new();
        return RankOperationLines(room, reference, _all.Where(x => x.ExpiresAt.HasValue && IsUsableUrl(x)));
    }

    private async Task<StreamEntry?> ChoosePlaybackLineAsync(List<StreamEntry> candidates, CancellationToken ct)
    {
        foreach (var entry in candidates.Take(6))
        {
            ct.ThrowIfCancellationRequested();
            var probe = await _probe.CheckAsync(entry, Math.Min(_settings.ProbeLimitKb, 16), ct);
            RecordLineProbe(entry, probe);
            if (probe.Reachable) return entry;
        }
        // Range rejection/timeouts do not establish decoder failure.
        return candidates.FirstOrDefault();
    }

    private void ShowManualUrl(string url)
    {
        var dialog = new Window { Owner = this, Title = "手动复制直播 URL", Width = 660, Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new WpfStackPanel { Margin = new Thickness(20) };
        var text = new WpfTextBox { Text = url, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Height = 90, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
        panel.Children.Add(new System.Windows.Controls.TextBlock { Text = "剪贴板不可用。请选中以下地址按 Ctrl+C，或保存 TXT。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10) });
        panel.Children.Add(text);
        var save = new WpfButton { Content = "保存此 URL 为 TXT", Margin = new Thickness(0,12,0,0) };
        save.Click += (_, _) =>
        {
            var file = new Microsoft.Win32.SaveFileDialog { FileName = "BiliSnagTide-url.txt", Filter = "文本文件|*.txt" };
            if (file.ShowDialog(dialog) == true)
            {
                try { System.IO.File.WriteAllText(file.FileName, url); }
                catch (Exception ex) { System.Windows.MessageBox.Show(dialog, "保存失败：" + ex.GetType().Name); }
            }
        };
        panel.Children.Add(save);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { text.Focus(); text.SelectAll(); };
        dialog.ShowDialog();
    }

    private void MarkAccountChecked()
    {
        _accountCheckedAt = DateTimeOffset.Now;
        SettingsAccountChecked.Text = "最近验证：" + _accountCheckedAt.Value.ToString("yyyy-MM-dd HH:mm:ss");
    }

    private void AccountValidate_Click(object sender, RoutedEventArgs e) => _ = ValidateAccountStatusAsync(true);

    private async Task ValidateAccountStatusAsync(bool manual)
    {
        if (_accountDialogOpen || _accountValidationInProgress || _isBusy) { if (manual) SetStatus("账号或解析任务正在运行，请稍后验证。"); return; }
        if (!_api.HasAuthenticatedSession) { if (manual) SetStatus("尚未登录，请先扫码。"); return; }
        _accountValidationInProgress = true;
        AccountValidateButton.IsEnabled = false;
        AccountSwitchButton.IsEnabled = false;
        AccountLogoutButton.IsEnabled = false;
        try
        {
            SettingsAccountStatus.Text = "正在验证登录状态…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var profile = await _api.GetLoggedInAccountAsync(timeout.Token);
            MarkAccountChecked();
            if (profile == null)
            {
                _api.ClearAuthenticatedCookies();
                bool deleted = AccountSessionStore.Delete();
                _loggedInAccount = null;
                RefreshAccountUi(deleted ? "B站确认会话失效，请重新扫码。" : "会话失效；本地会话文件删除失败，请检查目录权限。");
                if (!manual) _tray?.ShowBalloonTip(5000, "BiliSnagTide", "B站登录已失效，请重新扫码。", System.Windows.Forms.ToolTipIcon.Info);
            }
            else
            {
                _loggedInAccount = profile;
                RefreshAccountUi("登录有效 · 已验证账号信息");
                if (manual) SetStatus("账号会话有效。");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("账号验证暂时失败，保留会话", new Exception(ex.GetType().Name));
            SettingsAccountStatus.Text = "网络或接口异常 · 待验证（保留已有会话）";
            if (manual) SetStatus("暂时无法验证账号，未删除登录信息。");
        }
        finally
        {
            _accountValidationInProgress = false;
            AccountValidateButton.IsEnabled = _api.HasAuthenticatedSession;
            AccountSwitchButton.IsEnabled = true;
            AccountLogoutButton.IsEnabled = _api.HasAuthenticatedSession || System.IO.File.Exists(System.IO.Path.Combine(Storage.DataDir, "account-session.dpapi"));
        }
    }

    private string? ActiveFavoriteGroup => (FavoriteGroupFilter.SelectedItem as WpfComboBoxItem)?.Tag as string;

    private bool FavoriteMatches(object obj)
    {
        if (obj is not Favorite f) return false;
        string? group = ActiveFavoriteGroup;
        if (group != null && !string.Equals(f.GroupName ?? "", group, StringComparison.Ordinal)) return false;
        string query = FavoriteSearchBox?.Text.Trim() ?? "";
        return query.Length == 0 || new[] { f.Name, f.RoomId, f.Title }.Any(x => (x ?? "").Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshFavoriteGroups()
    {
        var current = ActiveFavoriteGroup;
        _groupUpdating = true;
        try
        {
            FavoriteGroupFilter.Items.Clear();
            FavoriteGroupFilter.Items.Add(new WpfComboBoxItem { Content = $"全部收藏 ({_favorites.Count})", Tag = null });
            FavoriteGroupFilter.Items.Add(new WpfComboBoxItem { Content = $"未分组 ({_favorites.Count(x => string.IsNullOrEmpty(x.GroupName))})", Tag = "" });
            foreach (string group in _settings.FavoriteGroups.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x))
                FavoriteGroupFilter.Items.Add(new WpfComboBoxItem { Content = $"{group} ({_favorites.Count(x => x.GroupName == group)})", Tag = group });
            FavoriteGroupFilter.SelectedItem = FavoriteGroupFilter.Items.OfType<WpfComboBoxItem>().FirstOrDefault(x => Equals(x.Tag, current)) ?? FavoriteGroupFilter.Items[0];
        }
        finally { _groupUpdating = false; }
        CollectionViewSource.GetDefaultView(FavoriteGrid.ItemsSource)?.Refresh();
    }

    private void FavoriteGroupFilter_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_groupUpdating && FavoriteGrid?.ItemsSource != null) CollectionViewSource.GetDefaultView(FavoriteGrid.ItemsSource)?.Refresh();
    }

    private void FavoriteSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_groupUpdating && FavoriteGrid?.ItemsSource != null) CollectionViewSource.GetDefaultView(FavoriteGrid.ItemsSource)?.Refresh();
    }

    private string GroupInput() => FavoriteGroupName.Text.Trim();

    private bool ValidNewGroup(string name) => name.Length is > 0 and <= 40 && name != "未分组" && name != "全部收藏" &&
        !_settings.FavoriteGroups.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));

    private void AddFavoriteGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = GroupInput();
        if (!ValidNewGroup(name)) { SetStatus("请输入 1–40 字且不重复的自定义分组名称。"); return; }
        _settings.FavoriteGroups.Add(name);
        SaveData(); RefreshFavoriteGroups(); SetStatus("已新建分组：" + name);
    }

    private void RenameFavoriteGroup_Click(object sender, RoutedEventArgs e)
    {
        var old = ActiveFavoriteGroup; var name = GroupInput();
        if (string.IsNullOrEmpty(old) || !ValidNewGroup(name)) { SetStatus("请选择自定义分组，并输入不重复的新名称。"); return; }
        foreach (var f in _favorites.Where(x => x.GroupName == old)) f.GroupName = name;
        _settings.FavoriteGroups.Remove(old); _settings.FavoriteGroups.Add(name);
        SaveData(); RefreshFavoriteGroups(); SetStatus("已重命名收藏分组。");
    }

    private void DeleteFavoriteGroup_Click(object sender, RoutedEventArgs e)
    {
        var group = ActiveFavoriteGroup;
        if (string.IsNullOrEmpty(group)) { SetStatus("请选择一个自定义分组。"); return; }
        if (System.Windows.MessageBox.Show(this, "删除分组后，其主播将移入未分组，收藏不会被删除。", "删除分组", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var f in _favorites.Where(x => x.GroupName == group)) f.GroupName = "";
        _settings.FavoriteGroups.Remove(group);
        SaveData(); RefreshFavoriteGroups(); SetStatus("分组已删除，收藏保留。");
    }

    private void MoveFavorites_Click(object sender, RoutedEventArgs e)
    {
        var selected = FavoriteGrid.SelectedItems.OfType<Favorite>().ToList();
        if (selected.Count == 0) { SetStatus("请按 Ctrl 或 Shift 选择要移动的主播。"); return; }
        string name = GroupInput();
        if (name == "未分组") name = "";
        var existing = _settings.FavoriteGroups.FirstOrDefault(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        if (name.Length > 0 && existing == null) { SetStatus("请填写已存在的目标分组名称，或留空移入未分组。"); return; }
        foreach (var f in selected) f.GroupName = existing ?? "";
        SaveData(); RefreshFavoriteGroups(); SetStatus($"已移动 {selected.Count} 个收藏。");
    }
}
