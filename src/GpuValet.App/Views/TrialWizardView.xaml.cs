using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GpuValet.App.Theming;
using GpuValet.App.ViewModels;

namespace GpuValet.App.Views;

public partial class TrialWizardView : UserControl
{
    private TrialWizardViewModel? _boundVm;
    private TrialStage _lastObservedStage;

    public TrialWizardView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm != null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundVm = DataContext as TrialWizardViewModel;
        if (_boundVm != null)
        {
            _lastObservedStage = _boundVm.Stage;
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm == null) return;

        if (e.PropertyName == nameof(TrialWizardViewModel.IsCheckingParked) && _boundVm.IsCheckingParked)
        {
            MotionHelper.StopAnimations(StageHost, StageSlideTransform);
            return;
        }

        if (e.PropertyName == nameof(TrialWizardViewModel.Stage) && _boundVm.Stage != _lastObservedStage)
        {
            _lastObservedStage = _boundVm.Stage;
            // What had the focus is about to be hidden. A button that was just used may have lost it already, to the window.
            if (IsKeyboardFocusWithin || IsVisible && Keyboard.FocusedElement is null or Window)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(FocusHeading));
            }
            if (IsVisible)
            {
                MotionHelper.AnimateEntrance(StageHost, StageSlideTransform, animationsAllowedByState: !_boundVm.IsCheckingParked);
            }
        }
    }

    /// <summary>Screen readers then say where the user is now, and Tab goes on from there.</summary>
    private void FocusHeading() => (_boundVm?.Stage switch
    {
        TrialStage.Consent => ConsentHeading,
        TrialStage.Progress => ProgressHeading,
        TrialStage.Result => ResultHeading,
        _ => ReadinessHeading,
    }).Focus();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        MotionHelper.StopAnimations(StageHost, StageSlideTransform);
    }
}
