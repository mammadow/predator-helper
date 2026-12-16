using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PredatorHelper.App.ViewModels;
using PredatorHelper.App.Views;

namespace PredatorHelper.App.Infrastructure;

/// <summary>View models that ask the user before destructive or long-running actions.</summary>
public interface IConfirmingViewModel
{
    Func<ConfirmationRequest, bool>? Confirm { get; set; }
}

/// <summary>
/// Common behavior for secondary windows: dark Windows 11 title bar, Esc closes, Ctrl+S saves,
/// a Save / Discard / Keep Editing prompt when closing with unsaved edits, and view model disposal.
/// </summary>
public static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    /// <summary>
    /// Set once the app is shutting down (after the exit prompt, on logoff, or after a crash). Closing
    /// windows then skip the per-window save prompt, which can't stop the shutdown anyway.
    /// </summary>
    public static bool IsAppExiting { get; set; }

    /// <summary>
    /// Shrinks a window that is designed larger than the screen's work area (a small or highly scaled screen), so its
    /// title bar and buttons stay on screen. It never goes below the window's minimum size.
    /// </summary>
    internal static void FitToWorkArea(Window window, Size workArea)
    {
        if (workArea.Width > 0 && window.Width > workArea.Width)
        {
            window.Width = Math.Max(window.MinWidth, workArea.Width);
        }

        if (workArea.Height > 0 && window.Height > workArea.Height)
        {
            window.Height = Math.Max(window.MinHeight, workArea.Height);
        }
    }

    public static void AttachSecondaryWindow(Window window, object viewModel)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(viewModel);

        bool closeConfirmed = false;

        FitToWorkArea(window, SystemParameters.WorkArea.Size);
        window.SourceInitialized += (_, _) => ApplyDarkTitleBar(window);

        if (viewModel is IConfirmingViewModel confirming)
        {
            confirming.Confirm = request => ConfirmDialog.Confirm(window, request);
        }

        window.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && !IsDropDownOpen(e.OriginalSource))
            {
                e.Handled = true;
                window.Close();
            }
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && viewModel is EditorViewModelBase editor)
            {
                e.Handled = true;

                // Push the focused TextBox's pending text into the view model before saving.
                if (Keyboard.FocusedElement is TextBox focusedBox)
                {
                    focusedBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                }

                _ = await editor.SaveAllAsync();
            }
        };

        window.Closing += async (_, e) =>
        {
            if (closeConfirmed || IsAppExiting || viewModel is not EditorViewModelBase { HasUnsavedChanges: true } editor)
            {
                return;
            }

            e.Cancel = true;
            ConfirmDialogResult choice = ConfirmDialog.Show(
                window,
                "Save your changes?",
                "This window has edits that haven't been applied yet. Save them before closing?",
                primaryLabel: "Save & Close",
                cancelLabel: "Keep Editing",
                secondaryLabel: "Discard");

            switch (choice)
            {
                case ConfirmDialogResult.Primary:
                    if (await editor.SaveAllAsync())
                    {
                        closeConfirmed = true;
                        CloseAfterClosingEvent(window);
                    }

                    break;
                case ConfirmDialogResult.Secondary:
                    closeConfirmed = true;
                    CloseAfterClosingEvent(window);
                    break;
            }
        };

        window.Closed += (_, _) =>
        {
            if (viewModel is IDisposable disposable)
            {
                disposable.Dispose();
            }
        };
    }

    /// <summary>
    /// WPF forbids Close() while the window is still raising Closing (a fast save completes synchronously),
    /// so the real close is queued until the current Closing handler has returned.
    /// </summary>
    private static void CloseAfterClosingEvent(Window window) =>
        window.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                window.Close();
            }
            catch (InvalidOperationException)
            {
                // Already closed or closing; nothing left to do.
            }
        });

    public static void ApplyDarkTitleBar(Window window)
    {
        try
        {
            nint hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == 0)
            {
                return;
            }

            int enabled = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, sizeof(int));
            }
        }
        catch
        {
            // Cosmetic only; older Windows builds simply keep the light caption.
        }
    }

    private static bool IsDropDownOpen(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is ComboBox { IsDropDownOpen: true })
            {
                return true;
            }

            DependencyObject? visualParent = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : null;

            // Popup content (the drop-down list) has no visual parent; hop through the logical tree.
            current = visualParent ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
