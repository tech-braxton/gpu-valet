using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

/// <summary>
/// Tracks live battery power draw and a rolling average for the current GPU state while on battery.
/// Resets on disconnect, charger change, or state change, and pauses updates while a trial checks the parked GPU.
/// </summary>
public sealed class PowerAverageTracker
{
    private readonly int _maxSamples;
    private readonly Queue<double> _samples = new();
    private ServiceState? _trackedState;
    private ParkedDetail _trackedDetail;
    private bool? _trackedOnCharger;

    public PowerAverageTracker(int maxSamples = 24)
    {
        _maxSamples = Math.Max(1, maxSamples);
    }

    public double? CurrentWatts { get; private set; }
    public double? AverageWatts => _samples.Count == 0 ? null : _samples.Average();
    public int SampleCount => _samples.Count;

    public void Reset()
    {
        _samples.Clear();
        CurrentWatts = null;
        _trackedState = null;
        _trackedOnCharger = null;
    }

    public void Update(Status status)
    {
        if (status == null) throw new ArgumentNullException(nameof(status));

        // Do not update live readings while the trial checks the parked GPU.
        if (status.State == ServiceState.Trial &&
            (status.Step == OperationStep.WatchingSleep || status.Step == OperationStep.CallingGpu))
        {
            return;
        }

        // While it is still turning off, a parked GPU uses power. That does not belong in the average of one that is off.
        if (_trackedState != status.State || _trackedDetail != status.Parked || _trackedOnCharger != status.OnCharger)
        {
            _samples.Clear();
            _trackedState = status.State;
            _trackedDetail = status.Parked;
            _trackedOnCharger = status.OnCharger;
        }

        if (status.OnCharger == true || status.Watts == null || double.IsNaN(status.Watts.Value) || status.Watts.Value < 0)
        {
            CurrentWatts = null;
            if (status.OnCharger == true)
            {
                _samples.Clear();
            }
            return;
        }

        CurrentWatts = status.Watts.Value;
        _samples.Enqueue(status.Watts.Value);
        while (_samples.Count > _maxSamples)
        {
            _samples.Dequeue();
        }
    }
}
