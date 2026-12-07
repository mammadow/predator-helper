using System.Windows;

namespace PredatorHelper.App.Infrastructure;

internal static class UiMarshal
{
    public static Action<Action> Resolve(Action<Action>? marshalToUi)
    {
        if (marshalToUi is not null)
        {
            return marshalToUi;
        }

        return action =>
        {
            Application? app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _ = app.Dispatcher.BeginInvoke(action);
            }
        };
    }
}
