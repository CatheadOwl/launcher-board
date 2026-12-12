using Avalonia.Controls;

namespace LauncherBoard.UI;

/* Content control of the one-step registration dialog. Pure glue:
 * the XAML binds to a RegisterDraft DataContext, MainWindow hosts it in an FAContentDialog. */
public partial class RegisterPanel : UserControl
{
    public RegisterPanel() => InitializeComponent();
}
