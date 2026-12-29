// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace System.Windows.Media
{
    internal static class PortableMediaContextRenderService
    {
        private static readonly object s_lock = new object();
        private static volatile Action<object, TimeSpan>[] s_renderRequests = Array.Empty<Action<object, TimeSpan>>();

        internal static bool IsEnabled => s_renderRequests.Length != 0;

        internal static IDisposable Register(Action requestRender)
        {
            ArgumentNullException.ThrowIfNull(requestRender);
            return Register((_, _) => requestRender());
        }

        internal static IDisposable Register(Action<TimeSpan> requestRender)
        {
            ArgumentNullException.ThrowIfNull(requestRender);
            return Register((_, delay) => requestRender(delay));
        }

        internal static IDisposable Register(Action<object, TimeSpan> requestRender)
        {
            ArgumentNullException.ThrowIfNull(requestRender);

            lock (s_lock)
            {
                Action<object, TimeSpan>[] current = s_renderRequests;
                var next = new Action<object, TimeSpan>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = requestRender;
                s_renderRequests = next;
            }

            return new Registration(requestRender);
        }

        internal static void RequestRender()
        {
            RequestRender(null, TimeSpan.Zero);
        }

        internal static void RequestRender(TimeSpan delay)
        {
            RequestRender(null, delay);
        }

        internal static void RequestRender(object invalidatedSource)
        {
            RequestRender(invalidatedSource, TimeSpan.Zero);
        }

        internal static void RequestRender(object invalidatedSource, TimeSpan delay)
        {
            Action<object, TimeSpan>[] renderRequests = s_renderRequests;
            if (renderRequests.Length == 0)
            {
                return;
            }

            if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            for (int i = 0; i < renderRequests.Length; i++)
            {
                renderRequests[i](invalidatedSource, delay);
            }
        }

        private sealed class Registration : IDisposable
        {
            private Action<object, TimeSpan> _requestRender;

            public Registration(Action<object, TimeSpan> requestRender)
            {
                _requestRender = requestRender;
            }

            public void Dispose()
            {
                Action<object, TimeSpan> requestRender = _requestRender;
                if (requestRender == null)
                {
                    return;
                }

                _requestRender = null;
                lock (s_lock)
                {
                    Action<object, TimeSpan>[] current = s_renderRequests;
                    int idx = Array.IndexOf(current, requestRender);
                    if (idx < 0)
                    {
                        return;
                    }

                    if (current.Length == 1)
                    {
                        s_renderRequests = Array.Empty<Action<object, TimeSpan>>();
                    }
                    else
                    {
                        var next = new Action<object, TimeSpan>[current.Length - 1];
                        if (idx > 0)
                        {
                            Array.Copy(current, 0, next, 0, idx);
                        }
                        if (idx + 1 < current.Length)
                        {
                            Array.Copy(current, idx + 1, next, idx, current.Length - idx - 1);
                        }
                        s_renderRequests = next;
                    }
                }
            }
        }
    }
}
