using Nexo.Desktop.ViewModels;

namespace Nexo.Desktop.Views;

internal sealed partial class ModInspectorPanel : WorkspacePanel
{
    internal ModInspectorPanel(MainWindowViewModel vm) : base("EmbeddedModsAndDependencies")
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (vm.IsEmbeddedModsOpen) vm.CloseEmbeddedModsCommand.Execute(null);
        };
    }
}
