using System;
using System.Collections.Generic;
using System.Linq;
using GpuValet.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GpuValet.Core.Tests;

internal static class Helpers
{
    public static Refusal Do(this Valet v, Command c) => v.Handle(new Request(1, c, c == Command.StartTrial ? Consent.Version : null)).Refusal;

    public static Status Must(this Valet v, Command c, ServiceState end)
    {
        Assert.AreEqual(Refusal.None, v.Do(c), $"{c} was refused");
        var s = v.GetStatus();
        Assert.AreEqual(end, s.State, $"after {c}: {s.LastOutcome}, {s.LastRefusal}\n" + string.Join("\n", ((FakeWindows)v.World.Clock).Lines));
        return s;
    }

    public static void IsClean(this FakeWindows w, string about = "") => Assert.AreEqual("", w.Leftovers(), about);

    public static SavedState State(this FakeWindows w) => w.Load().State ?? throw new AssertFailedException("no saved state");

    public static FakeWindows Parked()
    {
        var w = new FakeWindows();
        w.Service().Must(Command.Park, ServiceState.Parked);
        w.Events.Clear();
        return w;
    }

    public static int At(this List<string> events, string start)
    {
        var i = events.FindIndex(e => e.StartsWith(start, StringComparison.Ordinal));
        Assert.IsTrue(i >= 0, $"'{start}' did not happen: {string.Join(" > ", events)}");
        return i;
    }
}
