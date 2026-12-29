using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Accounts;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMicrosoftHelp), nameof(MicrosoftHelpText), nameof(MicrosoftHelpLabel), nameof(ShowMicrosoftSignIn), nameof(ShowMinecraftLinks))]
    private MicrosoftAccountException? _microsoftHelp;

    public bool HasMicrosoftHelp => MicrosoftHelp is not null;
    public bool ShowMicrosoftSignIn => !IsMsLoginActive && MicrosoftHelp?.Action != MicrosoftAccountAction.SignIn;
    public bool ShowMinecraftLinks => !IsMsLoginActive && !HasMicrosoftHelp && !CanManageMicrosoftCosmetics;
    private const string MinecraftStore = "https://www.xbox.com/games/store/minecraft-java-bedrock-edition-for-pc/9nxp44l49shj";
    public string MicrosoftHelpText => UiText.Get(MicrosoftHelp?.Message ?? "");
    public string MicrosoftHelpLabel => UiText.Get(MicrosoftHelp?.Action switch
    {
        MicrosoftAccountAction.SetUpXbox => "设置 Xbox 档案",
        MicrosoftAccountAction.CheckFamilySettings => "查看家庭设置",
        MicrosoftAccountAction.GetMinecraft => "获取 Minecraft",
        MicrosoftAccountAction.CreatePlayer => "创建玩家档案",
        _ => "微软正版登录"
    });

    private void RevealGameAccounts()
    {
        if (IsInSubpage) ClearSubpages();
        ActivePage = "launch";
        ActiveInstanceTab = "overview";
        IsAccountSwitcherOpen = true;
    }

    private void ShowMicrosoftHelp(MicrosoftAccountException issue)
    {
        RevealGameAccounts();
        MicrosoftHelp = issue;
    }

    [RelayCommand]
    private void DismissMicrosoftHelp() => MicrosoftHelp = null;

    [RelayCommand]
    private async Task ResolveMicrosoftHelpAsync()
    {
        if (MicrosoftHelp is not { } issue || !IsAccountSwitcherOpen) return;
        if (issue.Action == MicrosoftAccountAction.SignIn)
        {
            await LoginMicrosoftAccountCommand.ExecuteAsync(null);
            return;
        }
        // Destinations are local constants. The login endpoint cannot supply a browser target.
        OpenAccountPage(issue.Action switch
        {
            MicrosoftAccountAction.SetUpXbox => "https://www.xbox.com/",
            MicrosoftAccountAction.CheckFamilySettings => "https://account.microsoft.com/family/",
            MicrosoftAccountAction.GetMinecraft => MinecraftStore,
            MicrosoftAccountAction.CreatePlayer => "https://www.minecraft.net/msaprofile/mygames/editprofile",
            _ => null
        });
    }

    [RelayCommand]
    private void OpenMinecraftSite(string? page)
    {
        if (!IsAccountSwitcherOpen || !ShowMinecraftLinks) return;
        OpenAccountPage(page switch
        {
            "store" => MinecraftStore,
            "home" => UiText.LanguageCode == "zh-CN" ? "https://www.minecraft.net/zh-hans" : "https://www.minecraft.net/",
            _ => null
        });
    }

    private void OpenAccountPage(string? url)
    {
        if (url is null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAccountRemoval))]
    private GameAccount? _pendingAccountRemoval;
    public bool HasAccountRemoval => PendingAccountRemoval is not null;

    [RelayCommand]
    private void CopyGameAccountUuid(GameAccount? account)
    {
        if (account is null || !Guid.TryParse(account.Uuid, out var uuid)) return;
        try
        {
            System.Windows.Clipboard.SetText(uuid.ToString("D"));
            ShowToast("已复制玩家 UUID");
        }
        catch (System.Runtime.InteropServices.ExternalException) { ShowToast("剪贴板正在使用中，请稍后重试。", isError: true); }
    }

    [RelayCommand]
    private void RemoveGameAccount(GameAccount? account)
    {
        if (!IsAccountSwitcherOpen || account is null || !GameAccounts.Contains(account)) return;
        ClosePlayerRename();
        if (IsMsLoginActive) CancelMicrosoftLogin();
        DismissMicrosoftHelp();
        PendingAccountRemoval = account;
    }

    [RelayCommand]
    private void CancelAccountRemoval() => PendingAccountRemoval = null;

    [RelayCommand]
    private async Task ConfirmAccountRemovalAsync()
    {
        var account = PendingAccountRemoval;
        CancelAccountRemoval();
        if (account is null || !IsAccountSwitcherOpen || !GameAccounts.Contains(account)) return;
        try
        {
            await _gameAuth.RemoveAccountAsync(account.Id, _lifetime.Token);
            await RefreshGameAccountsAsync();
            ShowToast(UiText.Text("已移除游戏账户：{0}", account.Username));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }

    private void CancelMicrosoftCosmetics()
    {
        var old = _microsoftCosmeticsCts;
        _microsoftCosmeticsCts = null;
        old?.Cancel();
        IsMicrosoftCosmeticsBusy = false;
    }

    [RelayCommand]
    private Task RefreshMicrosoftCosmeticsAsync() =>
        SelectedGameAccount is { Kind: GameAccountKind.Microsoft } account && !IsMicrosoftCosmeticsBusy
            ? LoadMicrosoftCosmeticsAsync(account.Id)
            : Task.CompletedTask;

    private Task LoadMicrosoftCosmeticsAsync(Guid accountId) =>
        RunCosmeticsAsync(accountId, "正在读取正版皮肤与披风…",
            async ct => await _gameAuth.GetMicrosoftCosmeticsAsync(accountId, ct), null);

    public Task UploadMicrosoftSkinFromPathAsync(string skinFilePath)
    {
        if (SelectedGameAccount is not { Kind: GameAccountKind.Microsoft } account || IsMicrosoftCosmeticsBusy)
            return Task.CompletedTask;
        var variant = MicrosoftSkinVariantIndex == 1 ? "slim" : "classic";
        return RunCosmeticsAsync(account.Id, "正在上传皮肤…",
            async ct => await _gameAuth.UploadMicrosoftSkinAsync(account.Id, skinFilePath, variant, ct), "皮肤已更新。");
    }

    public Task SaveMicrosoftSkinToPathAsync(string outputPath)
    {
        if (SelectedGameAccount is not { Kind: GameAccountKind.Microsoft } account || IsMicrosoftCosmeticsBusy)
            return Task.CompletedTask;
        return RunCosmeticsAsync(account.Id, "正在保存当前皮肤…", async ct =>
        {
            await _gameAuth.DownloadMicrosoftSkinAsync(account.Id, outputPath, ct);
            return null;
        }, "当前皮肤已保存。");
    }

    [RelayCommand]
    private Task ApplyMicrosoftCapeAsync()
    {
        if (SelectedGameAccount is not { Kind: GameAccountKind.Microsoft } account ||
            SelectedMicrosoftCapeOption is not { } cape || !CanApplyMicrosoftCape) return Task.CompletedTask;
        return RunCosmeticsAsync(account.Id, "正在更新披风…",
            async ct => await _gameAuth.SetMicrosoftCapeAsync(account.Id, cape.Id, ct),
            cape.Id is null ? "已移除当前披风。" : "披风已更新。");
    }

    private async Task RunCosmeticsAsync(Guid accountId, string busy,
        Func<CancellationToken, Task<MinecraftCosmeticProfile?>> run, string? success)
    {
        if (SelectedGameAccount?.Id != accountId || _lifetime.IsCancellationRequested) return;
        CancelMicrosoftCosmetics();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _microsoftCosmeticsCts = request;
        var ct = request.Token;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(request, _microsoftCosmeticsCts)
            && SelectedGameAccount?.Id == accountId;
        try
        {
            IsMicrosoftCosmeticsBusy = true;
            MicrosoftCosmeticsStatus = busy;
            var cachedUrl = SelectedGameAccount.SkinUrl;
            if (success is null && MicrosoftSkinPreview is null && !string.IsNullOrWhiteSpace(cachedUrl))
            {
                var cached = await TryReadAvatarAsync(AvatarPath(cachedUrl), ct);
                if (!Current()) return;
                MicrosoftSkinPreview = cached;
            }
            var profile = await run(ct);
            if (!Current()) return;
            await SyncMicrosoftProfileAsync(accountId, ct);
            if (!Current()) return;
            var message = success ?? (profile?.SkinUrl is null ? "此账号当前没有启用的皮肤。" : "皮肤与披风信息已更新。");
            if (profile is not null)
            {
                ApplyMicrosoftCosmeticProfile(profile);
                if (profile.SkinUrl != cachedUrl || profile.SkinUrl is null) MicrosoftSkinPreview = null;
                if (profile.SkinUrl is { Length: > 0 } url && MicrosoftSkinPreview is null)
                {
                    var path = AvatarPath(url);
                    try
                    {
                        var preview = await TryReadAvatarAsync(path, ct);
                        if (preview is null)
                        {
                            await _gameAuth.DownloadSkinTextureAsync(url, path, ct);
                            preview = await TryReadAvatarAsync(path, ct);
                        }
                        if (!Current()) return;
                        MicrosoftSkinPreview = preview;
                        if (preview is null) message += " 暂时无法读取头像。";
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // A missing texture must not turn a successful profile change into a reported failure.
                        message += " 暂时无法读取头像。";
                    }
                }
            }
            if (!Current()) return;
            MicrosoftCosmeticsStatus = message;
            if (success is not null) ShowToast(success);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            MicrosoftCosmeticsStatus = UiText.Get(ex.Message);
            if (ex is MicrosoftAccountException help && IsAccountSwitcherOpen && !IsMsLoginActive)
                MicrosoftHelp = help;
            else if (success is not null) ShowToast(MicrosoftCosmeticsStatus, isError: true);
        }
        finally
        {
            if (ReferenceEquals(request, _microsoftCosmeticsCts))
            {
                _microsoftCosmeticsCts = null;
                IsMicrosoftCosmeticsBusy = false;
            }
        }
    }

    private static string AvatarPath(string url) => Path.Combine(NexoPaths.CacheDirectory, "skins",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))) + ".png");

    private static Task<BitmapSource?> TryReadAvatarAsync(string path, CancellationToken ct) =>
        Task.Run<BitmapSource?>(() =>
        {
            try
            {
                if (!File.Exists(path)) return null;
                return WpfUiHelper.LoadMinecraftAvatarHeadFromFile(path, outputSize: 64);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException
                or ArgumentException or FormatException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }, ct);

    private void ApplyMicrosoftCosmeticProfile(MinecraftCosmeticProfile profile)
    {
        MicrosoftSkinVariantIndex = string.Equals(profile.SkinVariant, "slim", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        StopCapePreviews();
        var previous = MicrosoftCapeOptions.Where(x => x.Preview is not null && x.Url is not null)
            .ToLookup(x => x.Url!, x => x.Preview, StringComparer.Ordinal);
        MicrosoftCapeOptions.Clear();
        MicrosoftCapeOptions.Add(new MicrosoftCapeOption(null, null, profile.Capes.All(cape => !cape.IsActive)));
        foreach (var cape in profile.Capes)
            MicrosoftCapeOptions.Add(new MicrosoftCapeOption(cape.Id, cape.Alias, cape.IsActive, cape.Url)
                { Preview = previous[cape.Url].FirstOrDefault() });
        SelectedMicrosoftCapeOption = MicrosoftCapeOptions.FirstOrDefault(option => option.IsActive)
            ?? MicrosoftCapeOptions.FirstOrDefault();

    }

    private CancellationTokenSource? _capePreviews;

    internal void StopCapePreviews()
    {
        _capePreviews?.Cancel();
        _capePreviews = null;
    }

    internal async Task LoadCapePreviewsAsync()
    {
        if (!IsAccountSwitcherOpen || !CanManageMicrosoftCosmetics || _lifetime.IsCancellationRequested || _capePreviews is not null) return;
        var missing = MicrosoftCapeOptions.Where(c => c.Url is { Length: > 0 } && c.Preview is null)
            .GroupBy(c => c.Url!, StringComparer.Ordinal).ToArray();
        if (missing.Length == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _capePreviews = request;
        var ct = request.Token;
        // Only while the selector is visible, at most two reads or downloads at once.
        var next = -1;
        async Task FetchAsync()
        {
            while (!ct.IsCancellationRequested)
            {
                var index = Interlocked.Increment(ref next);
                if (index >= missing.Length) return;
                var group = missing[index];
                var path = Path.Combine(NexoPaths.CacheDirectory, "capes",
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(group.Key))) + ".png");
                try
                {
                    var preview = await TryReadCapeAsync(path, ct);
                    if (preview is null)
                    {
                        await _gameAuth.DownloadSkinTextureAsync(group.Key, path, ct);
                        preview = await TryReadCapeAsync(path, ct);
                    }
                    if (ct.IsCancellationRequested || !ReferenceEquals(_capePreviews, request)) return;
                    foreach (var option in group) option.Preview = preview;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { _diag.Record("WARN", "CapePreview", ex.GetType().Name); }
            }
        }
        try { await Task.WhenAll(FetchAsync(), FetchAsync()); }
        finally { if (ReferenceEquals(_capePreviews, request)) _capePreviews = null; }
    }

    private static Task<BitmapSource?> TryReadCapeAsync(string path, CancellationToken ct) =>
        Task.Run<BitmapSource?>(() =>
        {
            try { return File.Exists(path) ? WpfUiHelper.LoadMinecraftCapeFront(path) : null; }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or
                ArgumentException or FormatException or UnauthorizedAccessException or InvalidDataException) { return null; }
        }, ct);

    internal async Task<BitmapSource?> ReadAccountHeadAsync(GameAccount account)
    {
        if (_lifetime.IsCancellationRequested || !account.IsMicrosoftProfile) return null;
        if (account.Id == SelectedGameAccount?.Id && account.SkinUrl == SelectedGameAccount.SkinUrl &&
            MicrosoftSkinPreview is not null) return MicrosoftSkinPreview;
        if (string.IsNullOrEmpty(account.SkinUrl)) return null;
        try { return await TryReadAvatarAsync(AvatarPath(account.SkinUrl), _lifetime.Token); }
        catch (OperationCanceledException) { return null; }
    }

    // Update only the verified player. A shortcut or the user may have selected a different player in the meantime.
    private async Task SyncMicrosoftProfileAsync(Guid accountId, CancellationToken ct, bool refreshAvatar = false)
    {
        try
        {
            var accounts = await _gameAuth.GetAccountsAsync(ct);
            if (ct.IsCancellationRequested) return;
            var current = accounts.FirstOrDefault(a => a.IsMicrosoftProfile && a.Id == accountId);
            var previous = GameAccounts.FirstOrDefault(a => a.Id == accountId);
            if (previous is null || previous == current) return;
            if (current is null)
            {
                // A non-renewable session may expire while the launcher stays open.
                // Never silently switch the requested launch to a different player.
                if (PendingAccountRemoval?.Id == accountId) CancelAccountRemoval();
                if (SelectedGameAccount?.Id == accountId) SelectedGameAccount = null;
                GameAccounts.Remove(previous);
                return;
            }
            if (!Guid.TryParse(previous.Uuid, out var previousUuid) ||
                !Guid.TryParse(current.Uuid, out var currentUuid) || previousUuid != currentUuid) return;
            if (PendingAccountRemoval?.Id == accountId) CancelAccountRemoval();
            GameAccounts[GameAccounts.IndexOf(previous)] = current;
            if (SelectedGameAccount?.Id != accountId) return;
            SelectedGameAccount = current;
            if (refreshAvatar && previous.SkinUrl != current.SkinUrl && !IsMicrosoftCosmeticsBusy)
            {
                MicrosoftSkinPreview = null;
                _ = LoadMicrosoftCosmeticsAsync(accountId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _diag.Record("WARN", "GameProfile", ex.GetType().Name); }
    }

    [RelayCommand]
    private async Task LoginMicrosoftAccountAsync()
    {
        if (_msLoginCts is not null || _lifetime.IsCancellationRequested) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = request.Token;
        _msLoginCts = request;
        DismissMicrosoftHelp();
        CancelAccountRemoval();
        RevealGameAccounts();
        IsMsLoginActive = true;
        _devicePageOpened = false;
        MsLoginStatusText = UiText.Get("正在向微软请求一次性授权代码…");
        try
        {
            var account = await _gameAuth.LoginMicrosoftAsync(prompt =>
            {
                WpfUiHelper.Post(() =>
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(_msLoginCts, request) || !IsMsLoginActive) return;
                    MsDeviceUserCode = prompt.UserCode;
                    MsDeviceVerifyUri = prompt.VerificationUri;
                    MsLoginStatusText = UiText.Get(prompt.Message);
                    OpenMicrosoftVerifyBrowserCommand.NotifyCanExecuteChanged();
                    CopyMicrosoftCodeCommand.NotifyCanExecuteChanged();
                    if (!NexoPaths.IsIsolated) _ = OpenDevicePageAfterDelayAsync(request);
                });
            }, ct);
            if (ct.IsCancellationRequested) return;
            IsMsLoginActive = false;
            // Reauthorizing the same UUID keeps its local ID. Discard any in-flight
            // previews from the previous login before reloading the same account.
            if (SelectedGameAccount?.Id == account.Id) SelectedGameAccount = null;
            await RefreshGameAccountsAsync();
            IsAccountSwitcherOpen = false;
            ShowToast(UiText.Text("已登录微软正版账户：{0}", account.Username));
        }
        catch (MicrosoftAccountException ex)
        {
            if (!ct.IsCancellationRequested && IsAccountSwitcherOpen) ShowMicrosoftHelp(ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsMsLoginActive)
        {
            if (!_lifetime.IsCancellationRequested) ShowToast("已取消微软正版登录");
        }
        catch (OperationCanceledException ex)
        {
            ShowToast(ex is TaskCanceledException ? "连接微软登录服务超时，请重试。" : "已取消微软正版登录");
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
        finally
        {
            if (ReferenceEquals(_msLoginCts, request))
            {
                _msLoginCts = null;
                ClearMicrosoftLoginPrompt();
            }
        }
    }

    private async Task OpenDevicePageAfterDelayAsync(CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), request.Token);
            if (!_devicePageOpened && ReferenceEquals(request, _msLoginCts) && CanOpenMicrosoftVerifyBrowser())
                OpenDevicePage(copyCode: true);
        }
        catch (OperationCanceledException) { }
    }

    private void ClearMicrosoftLoginPrompt()
    {
        IsMsLoginActive = false;
        MsDeviceUserCode = MsDeviceVerifyUri = MsLoginStatusText = "";
        OpenMicrosoftVerifyBrowserCommand.NotifyCanExecuteChanged();
        CopyMicrosoftCodeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelMicrosoftLogin()
    {
        _msLoginCts?.Cancel();
        ClearMicrosoftLoginPrompt();
    }

    private bool CanOpenMicrosoftVerifyBrowser() => IsMsLoginActive && _msLoginCts is { IsCancellationRequested: false }
        && !string.IsNullOrWhiteSpace(MsDeviceUserCode) && GameAuthenticationService.IsMicrosoftVerificationUri(MsDeviceVerifyUri);

    [RelayCommand(CanExecute = nameof(CanOpenMicrosoftVerifyBrowser))]
    private void CopyMicrosoftCode()
    {
        if (!CanOpenMicrosoftVerifyBrowser()) return;
        if (TryCopyMicrosoftCode()) ShowToast(UiText.Get("已复制登录代码"));
        else ShowToast(UiText.Get("剪贴板正在使用中，请稍后重试。"), isError: true);
    }

    private bool TryCopyMicrosoftCode()
    {
        try
        {
            System.Windows.Clipboard.SetText(MsDeviceUserCode);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException) { return false; }
    }

    [RelayCommand(CanExecute = nameof(CanOpenMicrosoftVerifyBrowser))]
    private void OpenMicrosoftVerifyBrowser() => OpenDevicePage(copyCode: false);

    private void OpenDevicePage(bool copyCode)
    {
        if (!CanOpenMicrosoftVerifyBrowser()) return;
        _devicePageOpened = true;
        var copied = copyCode && TryCopyMicrosoftCode();
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = MsDeviceVerifyUri, UseShellExecute = true
            });
            MsLoginStatusText = UiText.Get(copied ? "已复制登录代码并打开微软验证页，等待授权…" : "已打开微软验证页，请在浏览器中完成授权。");
        }
        catch (Exception)
        {
            var url = new Uri(MsDeviceVerifyUri).GetLeftPart(UriPartial.Path);
            MsLoginStatusText = UiText.Text("无法自动打开浏览器，请访问 {0} 并输入上方代码。", url);
        }
    }
}
