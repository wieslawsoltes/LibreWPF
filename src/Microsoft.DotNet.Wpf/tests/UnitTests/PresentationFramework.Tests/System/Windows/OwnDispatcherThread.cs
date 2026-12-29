// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.ExceptionServices;
using System.Threading;

namespace System.Windows;

/// <summary>Runs a layout test on a thread of its own: elements that other tests left in the layout queue of a shared dispatcher cannot fail it.</summary>
internal static class OwnDispatcherThread
{
    internal static void Run(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        })
        { IsBackground = true };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(1)), "The test did not finish.");
        failure?.Throw();
    }
}
