using Android.App;
using Android.Content;
using Android.OS;
using Drawables = global::RemoteManager.Android.Resource.Drawable;

namespace RemoteManager.Mobile;

[Service(Name = "io.github.clarkufa.remotemanager.SessionService", Exported = false)]
public sealed class SessionService : Service
{
    private const string ChannelId = "remote-sessions";
    private const int NotificationId = 31;
    private static SessionService running;
    private static bool starting;

    // Called on the main thread as user-started connections open or finish.
    internal static void Update()
    {
        if (!MainActivity.HasLiveSessions)
        {
            if (running is { } service)
            {
                running = null;
                service.StopForeground(StopForegroundFlags.Remove);
                service.StopSelf();
            }
            return;
        }
        if (starting || running != null) return;

        var context = Application.Context;
        using var intent = new Intent(context, typeof(SessionService));
        try
        {
            context.StartForegroundService(intent);
            starting = true;
            MainActivity.AskForNotifications();
        }
        catch (Java.Lang.IllegalStateException error)
        {
            global::Android.Util.Log.Warn(nameof(SessionService), error.Message);
        }
    }

    /// <summary>Android does not show a notification posted before the permission was granted: post it again.</summary>
    internal static void Refresh() => running?.Show();

    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
    {
        Show();
        starting = false;
        running = this;
        Update();
        return StartCommandResult.NotSticky;
    }

    private void Show()
    {
        using var manager = (NotificationManager)GetSystemService(NotificationService);
        using var channel = new NotificationChannel(ChannelId, "Удалённые сеансы", NotificationImportance.Low);
        manager.CreateNotificationChannel(channel);
        using var open = new Intent(this, typeof(MainActivity));
        open.SetAction(Intent.ActionMain);
        open.AddCategory(Intent.CategoryLauncher);
        open.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        using var pending = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable);
        using var notification = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Drawables.ic_terminal)
            .SetContentTitle("Remote Manager")
            .SetContentText("Активные удалённые сеансы")
            .SetContentIntent(pending)
            .SetOngoing(true)
            .SetShowWhen(false)
            .Build();
        StartForeground(NotificationId, notification);
    }

    public override IBinder OnBind(Intent intent) => null;

    public override void OnDestroy()
    {
        if (running == this) running = null;
        base.OnDestroy();
    }
}
