using Android.Content;
using Android.Views;
using Android.Widget;
using RemoteManager.Files;
using Uri = Android.Net.Uri;

namespace RemoteManager.Mobile;

public sealed partial class MainActivity
{
    private const int UpdatePermissionRequest = 82;
    private readonly CancellationTokenSource updateLifetime = new();
    private GitHubUpdates.Update availableUpdate;
    private string updateStatus = "", downloadedUpdate;
    private bool checkingUpdate, downloadingUpdate;
    private ImageButton updateIndicator;
    private Button updateAction;
    private TextView updateStatusView;
    private string InstalledVersion
    {
        get
        {
            using var info = AndroidUpdates.ReadPackage(this);
            return info?.VersionName ?? "";
        }
    }

    private void StartUpdateChecks()
    {
        var prefs = GetPreferences(FileCreationMode.Private)!;
        if (!prefs.GetBoolean("auto-update-check", true)) return;
        long lastCheck = prefs.GetLong("last-update-check", 0);
        if (lastCheck != 0 && DateTime.UtcNow.Ticks - lastCheck < TimeSpan.FromHours(6).Ticks) return;
        _ = CheckUpdates(automatic: true);
    }

    private void ShowUpdates()
    {
        Begin(Page.Updates, "Обновления", tabs: false, back: ShowSettings);
        var content = Column();
        content.SetPadding(Dp(Gutter), Dp(2), Dp(Gutter), Dp(16));
        body.AddView(Scroller(content), Match(1));

        var card = Column();
        card.SetPadding(Dp(16), Dp(16), Dp(16), Dp(16));
        card.Background = Shape(Surface, 18, true);
        var head = Row();
        var symbol = SymbolView(Symbol.Refresh, SelectedInk);
        symbol.Background = Shape(Selected, 13);
        head.AddView(symbol, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        Space(head, 12);
        var caption = Column();
        caption.AddView(Label("Remote Manager", 17, bold: true));
        caption.AddView(Label("Версия " + InstalledVersion, 14, muted: true));
        head.AddView(caption, Share());
        card.AddView(head, Match());
        Space(card, 14);

        updateStatusView = Label("", 14, muted: true);
        updateStatusView.AccessibilityLiveRegion = AccessibilityLiveRegion.Polite;
        card.AddView(updateStatusView, Match());
        Space(card, 8);
        updateAction = ActionButton("Проверить обновления", () => _ = UpdateAction(),
            primary: true, icon: Symbol.Download);
        card.AddView(updateAction, Match());
        content.AddView(card, Match());

        Space(content, 16);
        var auto = new Switch(this)
        {
            Text = "Проверять автоматически",
            TextSize = 15,
            Checked = GetPreferences(FileCreationMode.Private)!.GetBoolean("auto-update-check", true),
        };
        auto.SetMinHeight(Dp(52));
        auto.SetTextColor(Ink);
        auto.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        auto.Background = Shape(Surface, 12, true);
        auto.CheckedChange += (_, e) =>
        {
            GetPreferences(FileCreationMode.Private)!.Edit()!.PutBoolean("auto-update-check", e.IsChecked)!.Apply();
            if (e.IsChecked && availableUpdate == null) _ = CheckUpdates(automatic: true);
        };
        content.AddView(auto, Match());
        Space(content, 8);
        content.AddView(ActionButton("GitHub Releases", () =>
        {
            using var intent = new Intent(Intent.ActionView, Uri.Parse(GitHubUpdates.Repository + "/releases"));
            try { StartActivity(intent); }
            catch (ActivityNotFoundException) { Message("Обновления", "На устройстве нет приложения для открытия ссылки."); }
        }, icon: Symbol.Right, quiet: true, alignStart: true), Match());
        RefreshUpdateViews();
    }

    private void RefreshUpdateViews()
    {
        if (IsFinishing || IsDestroyed) return;
        if (updateIndicator != null)
            updateIndicator.Visibility = availableUpdate == null ? ViewStates.Gone : ViewStates.Visible;
        if (updateStatusView != null)
        {
            updateStatusView.Visibility = updateStatus.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
            if (updateStatusView.Text != updateStatus) updateStatusView.Text = updateStatus;
        }
        if (updateAction != null)
        {
            updateAction.Text = downloadedUpdate != null ? "Установить" :
                availableUpdate != null ? "Загрузить " + availableUpdate.Version : "Проверить обновления";
            updateAction.Enabled = !checkingUpdate && !downloadingUpdate;
            updateAction.Alpha = updateAction.Enabled ? 1f : .65f;
        }
    }

    private void SetUpdateStatus(string text)
    {
        updateStatus = text;
        RefreshUpdateViews();
    }

    private async Task CheckUpdates(bool automatic)
    {
        if (checkingUpdate || downloadingUpdate || updateLifetime.IsCancellationRequested) return;
        checkingUpdate = true;
        SetUpdateStatus("Проверка обновлений…");
        if (automatic)
            GetPreferences(FileCreationMode.Private)!.Edit()!.PutLong("last-update-check", DateTime.UtcNow.Ticks)!.Apply();
        try
        {
            var next = await GitHubUpdates.CheckAsync(InstalledVersion, AndroidUpdates.Asset, AndroidUpdates.MaximumSize, updateLifetime.Token);
            if (next != availableUpdate) downloadedUpdate = null;
            availableUpdate = next;
            SetUpdateStatus(next == null ? "Доступных обновлений нет." : "Доступна версия " + next.Version + ".");
        }
        catch (OperationCanceledException) when (updateLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            SetUpdateStatus(automatic ? "Не удалось проверить обновления." : "Не удалось проверить обновления.\n" + error.Message);
        }
        finally { checkingUpdate = false; RefreshUpdateViews(); }
    }

    private async Task UpdateAction()
    {
        if (checkingUpdate || downloadingUpdate) return;
        if (downloadedUpdate != null) { await RequestInstall(); return; }
        if (availableUpdate is not { } release) { await CheckUpdates(automatic: false); return; }

        downloadingUpdate = true;
        SetUpdateStatus("Загрузка 0 %");
        try
        {
            var progress = new Progress<int>(value =>
            {
                if (downloadingUpdate) SetUpdateStatus($"Загрузка {value} %");
            });
            var context = ApplicationContext!;
            downloadedUpdate = await Task.Run(() => AndroidUpdates.PrepareAsync(context, release, progress, updateLifetime.Token));
            SetUpdateStatus("Версия " + release.Version + " готова к установке.");
        }
        catch (OperationCanceledException) when (updateLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            SetUpdateStatus(error.Message);
        }
        finally { downloadingUpdate = false; RefreshUpdateViews(); }
    }

    private async Task RequestInstall()
    {
        if (downloadedUpdate == null || IsFinishing || IsDestroyed) return;
        if (terminals.Count + desktops.Count > 0 &&
            !await Confirm("Установить обновление?", "Во время установки открытые сеансы завершатся.", "Продолжить")) return;
        try
        {
            if (PackageManager!.CanRequestPackageInstalls())
                LaunchInstaller();
            else
            {
                SetUpdateStatus("Разрешите установку из Remote Manager в настройках Android.");
                using var settings = new Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    Uri.Parse("package:" + PackageName));
                StartActivityForResult(settings, UpdatePermissionRequest);
            }
        }
        catch (Exception error) { SetUpdateStatus("Установка недоступна.\n" + error.Message); }
    }

    private void OnUpdatePermissionReturn()
    {
        if (downloadedUpdate == null) return;
        if (PackageManager!.CanRequestPackageInstalls())
        {
            try { LaunchInstaller(); }
            catch (Exception error) { SetUpdateStatus("Установка недоступна.\n" + error.Message); }
        }
        else SetUpdateStatus("Ожидается разрешение на установку.");
    }

    private void LaunchInstaller()
    {
        if (!File.Exists(downloadedUpdate))
        {
            downloadedUpdate = null;
            SetUpdateStatus("Загрузите обновление ещё раз.");
            return;
        }
        var uri = UpdateApkProvider.Downloaded;
        using var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, AndroidUpdates.Mime);
        intent.ClipData = ClipData.NewRawUri(AndroidUpdates.Asset, uri);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        StartActivity(intent);
        SetUpdateStatus("Подтвердите установку в Android.");
    }
}
