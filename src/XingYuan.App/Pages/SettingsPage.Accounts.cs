using System.Windows;
using System.Windows.Controls;
using XingYuan.Core.Hosting;

namespace XingYuan.App.Pages;

/// <summary>
/// 设置页的「账号档案」一块（3-6）：列表 + 新建 + 重命名 + 改服区 + 切换到该档案。
/// 写操作全部交给 Core 的 AccountRegistry（不可变快照 + 原子落盘）；这里只负责把具名原因翻成中文、
/// 只读时禁用写入口。首版没有删除/合并/导出：档案里只存「本机怎么找它」，删了没法从别处恢复。
/// </summary>
public partial class SettingsPage
{
    /// <summary>重画列表时会触发选中变化，用它挡掉重入（否则 Select → Refresh → Select 会打转）。</summary>
    private bool _accountsSyncing;

    /// <summary>页面加载完才接事件：未加载时重画列表会丢掉用户正在编辑的选中项。</summary>
    private void ConnectAccounts()
    {
        if (_host is null) return;
        _host.AccountsChanged += RefreshAccounts;
        RefreshAccounts();
    }

    private void DisconnectAccounts()
    {
        if (_host is null) return;
        _host.AccountsChanged -= RefreshAccounts;
    }

    /// <summary>重画档案列表，再刷新按钮与只读提示。</summary>
    private void RefreshAccounts()
    {
        var selectedId = SelectedAccountId();
        _accountsSyncing = true;
        try
        {
            AccountList.Items.Clear();
            if (_host?.Accounts is { } accounts)
            {
                foreach (var profile in accounts.Profiles)
                {
                    var item = new ListBoxItem { Content = AccountLine(profile), Tag = profile.AccountId };
                    AccountList.Items.Add(item);
                    if (string.Equals(profile.AccountId, selectedId, StringComparison.Ordinal))
                    {
                        AccountList.SelectedItem = item;
                    }
                }
            }

            if (AccountList.SelectedItem is null && AccountList.Items.Count > 0) AccountList.SelectedIndex = 0;
            AccountEmptyText.Visibility = AccountList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _accountsSyncing = false;
        }

        RefreshAccountButtons();
    }

    /// <summary>按钮与提示：只读注册表时禁用全部写入口，切换也一起禁（档案表不可信时不该动服务）。</summary>
    private void RefreshAccountButtons()
    {
        var accounts = _host?.Accounts;
        var snapshot = _host?.AccountSnapshot;
        var selected = SelectedProfile();

        AccountCurrentText.Text = CurrentLine(snapshot, accounts);
        AccountReadOnlyText.Visibility = accounts is { ReadOnly: true } ? Visibility.Visible : Visibility.Collapsed;
        if (accounts is { ReadOnly: true })
        {
            AccountReadOnlyText.Text = $"档案文件已只读：{MainWindow.AccountReason(accounts.ReadOnlyReason)}";
        }

        var blocked = accounts is null || accounts.ReadOnly;
        var busy = snapshot is { IsSwitching: true };
        AccountCreateButton.IsEnabled = !blocked;
        AccountRenameButton.IsEnabled = !blocked && selected is not null && !busy;
        AccountRegionButton.IsEnabled = !blocked && selected is not null && !busy;
        // 切换在事务里排队等它结束；失败态也允许点——点了会先恢复再重试。
        AccountSwitchButton.IsEnabled = !blocked && selected is not null && !busy;
        SyncEditors(selected);
    }

    private AccountProfile? SelectedProfile() => _host?.Accounts?.Find(SelectedAccountId());

    private string? SelectedAccountId() => (AccountList.SelectedItem as ListBoxItem)?.Tag as string;

    private static string AccountLine(AccountProfile profile)
        => $"{profile.Label} · 服区 {profile.RegionId}{(profile.IsDefault ? " · 默认档案" : string.Empty)}";

    private static string CurrentLine(AccountSessionSnapshot? snapshot, AccountRegistryState? accounts)
    {
        if (snapshot is null) return "当前档案 --";
        var label = accounts?.Find(snapshot.AccountId)?.Label ?? snapshot.AccountId;
        var line = $"当前档案 {label} · 服区 {snapshot.RegionId} · 代次 #{snapshot.Generation}";
        return snapshot.State switch
        {
            AccountSessionState.AwaitingStop => $"{line}（等旧服务确认停止）",
            AccountSessionState.Switching => $"{line}（正在拆旧开新）",
            AccountSessionState.Failed => $"{line}（切换失败：{MainWindow.AccountReason(snapshot.Reason)}）",
            _ => line,
        };
    }

    /// <summary>输入框跟着选中项走；只在空的时候填，别把用户正在敲的名字冲掉。</summary>
    private void SyncEditors(AccountProfile? profile)
    {
        if (profile is null) return;
        if (AccountLabelBox.Text.Trim().Length == 0) AccountLabelBox.Text = profile.Label;
        if (AccountRegionBox.Text.Trim().Length == 0) AccountRegionBox.Text = profile.RegionId;
    }

    // ===== 动作 =====

    private void OnAccountSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_accountsSyncing) return;
        if (SelectedProfile() is { } profile)
        {
            AccountLabelBox.Text = profile.Label;
            AccountRegionBox.Text = profile.RegionId;
        }

        RefreshAccountButtons();
    }

    private void OnAccountCreateClicked(object sender, RoutedEventArgs e)
    {
        var accounts = _host?.Accounts;
        if (_host is null || accounts is null) return;
        var region = AccountRegionBox.Text.Trim();
        try
        {
            var created = AccountRegistry.Create(accounts, AccountLabelBox.Text, region.Length == 0 ? null : region);
            AccountResultText.Text = $"已新建档案：{created.Label} · 服区 {created.RegionId}";
            _host.Append($"新建档案：{created.AccountId}/{created.RegionId}");
            _host.LoadAccounts();
        }
        catch (AccountRegistryException ex)
        {
            AccountResultText.Text = MainWindow.AccountReason(ex.Reason);
            _host.Append($"新建档案失败：{ex.Reason}");
        }
    }

    private void OnAccountRenameClicked(object sender, RoutedEventArgs e)
    {
        var accounts = _host?.Accounts;
        var profile = SelectedProfile();
        if (_host is null || accounts is null || profile is null)
        {
            AccountResultText.Text = "先在列表里选一个档案";
            return;
        }

        try
        {
            var updated = AccountRegistry.Rename(accounts, profile.AccountId, AccountLabelBox.Text);
            AccountResultText.Text = $"已改名：{updated.Label}";
            _host.Append($"档案改名：{updated.AccountId} → {updated.Label}");
            _host.LoadAccounts();
        }
        catch (AccountRegistryException ex)
        {
            AccountResultText.Text = MainWindow.AccountReason(ex.Reason);
            _host.Append($"档案改名失败：{ex.Reason}");
        }
    }

    private void OnAccountRegionClicked(object sender, RoutedEventArgs e)
    {
        var accounts = _host?.Accounts;
        var profile = SelectedProfile();
        if (_host is null || accounts is null || profile is null)
        {
            AccountResultText.Text = "先在列表里选一个档案";
            return;
        }

        try
        {
            var updated = AccountRegistry.SetRegion(accounts, profile.AccountId, AccountRegionBox.Text);
            AccountResultText.Text = $"已改服区：{updated.Label} → {updated.RegionId}（代次升到 {updated.Generation}）";
            _host.Append($"档案改服区：{updated.AccountId} → {updated.RegionId}");
            _host.LoadAccounts();
        }
        catch (AccountRegistryException ex)
        {
            AccountResultText.Text = MainWindow.AccountReason(ex.Reason);
            _host.Append($"档案改服区失败：{ex.Reason}");
        }
    }

    private void OnAccountSwitchClicked(object sender, RoutedEventArgs e)
    {
        var profile = SelectedProfile();
        if (_host is null || profile is null)
        {
            AccountResultText.Text = "先在列表里选一个档案";
            return;
        }

        // 失败态先恢复再重试：会话只有回到 Idle 才能开新事务。
        if (_host.AccountSnapshot is { State: AccountSessionState.Failed }) _host.RecoverAccountSession();
        var started = _host.BeginAccountSwitch(profile);
        AccountResultText.Text = started
            ? $"已开始切换：{profile.Label}（等旧服务确认停止，完成后状态栏会更新）"
            : $"未切换：{_host.AccountStatusNote}";
        RefreshAccountButtons();
    }
}
