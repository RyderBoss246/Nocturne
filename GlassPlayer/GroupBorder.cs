using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace GlassPlayer;

/// <summary>
/// A Border that screen readers (and Windows' accessibility tools) see as a named group. A plain Border is invisible
/// to them: its controls would float loose, with nothing saying what they belong to.
/// </summary>
public sealed class GroupBorder : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer : FrameworkElementAutomationPeer
    {
        public Peer(GroupBorder owner) : base(owner) { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(GroupBorder);
    }
}
