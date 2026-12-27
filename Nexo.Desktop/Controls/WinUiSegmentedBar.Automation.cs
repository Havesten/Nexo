using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using Point = System.Windows.Point;

namespace Nexo.Desktop.Controls;

public sealed partial class WinUiSegmentedBar
{
    // Only allocate tab peers when accessibility is in use. The drawn bar still has no visual children.
    protected override AutomationPeer OnCreateAutomationPeer() => new SegmentBarPeer(this);

    private void InvalidateSegmentPeers()
    {
        if (UIElementAutomationPeer.FromElement(this) is SegmentBarPeer peer)
        {
            peer.ResetChildrenCache();
            peer.InvalidatePeer();
        }
    }

    private void RaiseSelectionChanged(string? previous)
    {
        if (UIElementAutomationPeer.FromElement(this) is SegmentBarPeer peer)
            peer.NotifySelection(previous);
    }

    private sealed class SegmentBarPeer(WinUiSegmentedBar bar) : FrameworkElementAutomationPeer(bar), ISelectionProvider
    {
        private readonly Dictionary<WinUiSegmentOption, SegmentPeer> _segments = [];
        public bool CanSelectMultiple => false;
        public bool IsSelectionRequired => bar.Items.Count > 0;
        public override object? GetPattern(PatternInterface pattern) =>
            pattern == PatternInterface.Selection ? this : base.GetPattern(pattern);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;
        protected override string GetClassNameCore() => nameof(WinUiSegmentedBar);
        protected override List<AutomationPeer> GetChildrenCore()
        {
            var displayed = bar.Items;
            foreach (var removed in _segments.Keys.Where(x => !displayed.Contains(x)).ToArray())
                _segments.Remove(removed);
            var peers = new List<AutomationPeer>(displayed.Count);
            foreach (var option in displayed)
            {
                if (!_segments.TryGetValue(option, out var peer))
                    _segments[option] = peer = new SegmentPeer(bar, this, option);
                peers.Add(peer);
            }
            return peers;
        }

        public IRawElementProviderSimple[] GetSelection()
        {
            var index = bar.GetSelectedIndex();
            if (index < 0 || GetChildren() is not { } peers || index >= peers.Count) return [];
            return [ProviderFromPeer(peers[index])];
        }

        internal void NotifySelection(string? previous)
        {
            foreach (var (option, peer) in _segments.ToArray())
            {
                var selected = peer.IsSelected;
                var prior = option.Key == previous;
                if (selected == prior) continue;
                peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, prior, selected);
                if (selected) peer.RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);
            }
        }
    }

    private sealed class SegmentPeer(WinUiSegmentedBar bar, SegmentBarPeer parent, WinUiSegmentOption item)
        : AutomationPeer, ISelectionItemProvider
    {
        private int Index
        {
            get
            {
                for (var i = 0; i < bar.Items.Count; i++)
                    if (ReferenceEquals(bar.Items[i], item)) return i;
                return -1;
            }
        }
        public bool IsSelected => Index is >= 0 and var index && index == bar.GetSelectedIndex();
        public IRawElementProviderSimple SelectionContainer => ProviderFromPeer(parent);
        public override object? GetPattern(PatternInterface pattern) => pattern == PatternInterface.SelectionItem ? this : null;
        public void Select()
        {
            EnsureAvailable();
            bar.ActivateOption(item.Key);
        }
        private void EnsureAvailable()
        {
            if (!bar.IsEnabled) throw new ElementNotEnabledException();
            if (!bar.IsVisible || Index < 0) throw new ElementNotAvailableException();
        }
        public void AddToSelection()
        {
            if (!IsSelected) throw new InvalidOperationException();
        }
        public void RemoveFromSelection()
        {
            if (IsSelected) throw new InvalidOperationException();
        }

        protected override Rect GetBoundingRectangleCore()
        {
            var index = Index;
            if (index < 0 || index >= bar._slotLeft.Length || !bar.IsVisible ||
                PresentationSource.FromVisual(bar) is null) return Rect.Empty;
            var x = bar._slotLeft[index];
            return new Rect(bar.PointToScreen(new Point(x, bar.PadY)),
                bar.PointToScreen(new Point(x + bar._slotWidth[index], bar.ActualHeight - bar.PadY)));
        }

        protected override Point GetClickablePointCore()
        {
            var bounds = GetBoundingRectangleCore();
            return bounds.IsEmpty ? new(double.NaN, double.NaN) :
                new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        }

        protected override bool IsOffscreenCore() => !bar.IsVisible || Index < 0 || parent.IsOffscreen();
        protected override string GetNameCore() => UiText.Get(item.Label);
        protected override string GetAutomationIdCore() => item.Key;
        protected override string GetClassNameCore() => nameof(WinUiSegmentOption);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
        protected override bool HasKeyboardFocusCore() => bar.IsKeyboardFocused && IsSelected;
        protected override bool IsKeyboardFocusableCore() => bar.Focusable && IsEnabledCore();
        protected override bool IsEnabledCore() => bar.IsEnabled && Index >= 0;
        protected override void SetFocusCore()
        {
            EnsureAvailable();
            bar.SetCurrentValue(SelectedKeyProperty, item.Key);
            bar.Focus();
        }
        protected override int GetPositionInSetCore() => Index + 1;
        protected override int GetSizeOfSetCore() => bar.Items.Count;
        protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.Horizontal;
        protected override bool IsPasswordCore() => false;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsRequiredForFormCore() => false;
        protected override string GetItemTypeCore() => "";
        protected override string GetItemStatusCore() => "";
        protected override string GetHelpTextCore() => "";
        protected override string GetAcceleratorKeyCore() => "";
        protected override string GetAccessKeyCore() => "";
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override List<AutomationPeer>? GetChildrenCore() => null;
    }
}
