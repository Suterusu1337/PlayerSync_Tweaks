using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;

namespace PlayerSyncTweaks.Services;

public sealed class NotificationService(IChatGui chat, INotificationManager notifications)
{
    private const string Prefix = "[PlayerSync Tweaks] ";

    public void ShowChat(string message, NotificationType type)
    {
        switch (type)
        {
            case NotificationType.Info:
                chat.Print(new SeStringBuilder().AddText(Prefix + "Info: ").AddItalics(message).BuiltString);

                break;
            case NotificationType.Warning:
                chat.Print(new SeStringBuilder().AddText(Prefix).AddUiForeground("Warning: " + message, 31).BuiltString);

                break;
            case NotificationType.Error:
                chat.PrintError(new SeStringBuilder().AddText(Prefix + "Error: " + message).BuiltString);

                break;
        }
    }

    public void ShowToast(string title, string message, NotificationType type)
    {
        notifications.AddNotification(new Notification { Title = title, Content = message, Type = type });
    }
}
