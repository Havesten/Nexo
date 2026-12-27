namespace Nexo.Desktop.Views;

public sealed partial class ToolsHubView : System.Windows.Controls.UserControl
{
    public ToolsHubView() => InitializeComponent();

    private void OnPreviewUpdated(object sender, System.Windows.Data.DataTransferEventArgs e)
    {
        if (sender is System.Windows.Controls.Image { Source: not null } image)
            Controls.NexoAnimator.PlaySlideFadeIn(image, 7, 180);
    }
}
