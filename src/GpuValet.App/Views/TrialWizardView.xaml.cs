using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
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

        if (e.PropertyName == nameof(TrialWizardViewModel.IsMeasuring) && _boundVm.IsMeasuring)
        {
            MotionHelper.StopAnimations(StageHost, StageSlideTransform);
            return;
        }

        if (e.PropertyName == nameof(TrialWizardViewModel.Stage) && _boundVm.Stage != _lastObservedStage)
        {
            _lastObservedStage = _boundVm.Stage;
            if (IsVisible)
            {
                MotionHelper.AnimateEntrance(StageHost, StageSlideTransform, animationsAllowedByState: !_boundVm.IsMeasuring);
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        MotionHelper.StopAnimations(StageHost, StageSlideTransform);
    }
}
