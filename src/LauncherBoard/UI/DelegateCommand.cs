using System.Windows.Input;

namespace LauncherBoard.UI;

/* TrayIcon 的左键行为走 Command 属性(Avalonia 托盘无 Clicked 事件)。恒可执行,够用。 */
public sealed class DelegateCommand : ICommand
{
    readonly Action<object?> _execute;

    public DelegateCommand(Action<object?> execute) => _execute = execute;

    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _execute(parameter);
}
