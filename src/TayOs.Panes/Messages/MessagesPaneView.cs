namespace TayOs.Components.Panes.Messages;

public sealed class MessagesPaneView : ControlPaneView<MessagesTab>, IPaneView
{
    public override string Id => "messages";
    public override string Title => "Messages";
    public override string Icon => "❝";
}
