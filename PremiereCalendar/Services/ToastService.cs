namespace PremiereCalendar.Services;

public enum ToastKind
{
    Success,
    Error,
    Info
}

public sealed record ToastMessage(Guid Id, ToastKind Kind, string Title, string Message)
{
    private const int MaxToasts = 4;

    /// <summary>Error toasts stay until dismissed, so a repeat replaces its twin and the stack is capped.</summary>
    public static void AddTo(List<ToastMessage> toasts, ToastMessage toast)
    {
        toasts.RemoveAll(existing => existing.Title == toast.Title && existing.Message == toast.Message);
        toasts.Add(toast);
        while (toasts.Count > MaxToasts)
        {
            // Never push out an undismissed error while an older non-error toast can go instead. The new toast always shows.
            var oldest = toasts.FindIndex(0, toasts.Count - 1, existing => existing.Kind != ToastKind.Error);
            toasts.RemoveAt(oldest >= 0 ? oldest : 0);
        }
    }
}
