using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace GpuValet.App.Views;

/// <summary>A button that opens a page. Screen readers see a tab, and hear which one is selected.</summary>
public sealed class NavButton : Button
{
    public static readonly DependencyProperty IsCurrentProperty =
        DependencyProperty.Register(nameof(IsCurrent), typeof(bool), typeof(NavButton), new PropertyMetadata(false, OnIsCurrentChanged));

    public bool IsCurrent
    {
        get => (bool)GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }

    private static void OnIsCurrentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && UIElementAutomationPeer.FromElement((NavButton)d) is { } peer)
        {
            peer.RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer : ButtonAutomationPeer, ISelectionItemProvider
    {
        public Peer(NavButton owner) : base(owner) { }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
        public override object GetPattern(PatternInterface pattern) => pattern == PatternInterface.SelectionItem ? this : base.GetPattern(pattern);

        public bool IsSelected => ((NavButton)Owner).IsCurrent;
        public IRawElementProviderSimple? SelectionContainer => null;
        public void Select() => ((IInvokeProvider)this).Invoke();
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { }      // one page is always open
    }
}
