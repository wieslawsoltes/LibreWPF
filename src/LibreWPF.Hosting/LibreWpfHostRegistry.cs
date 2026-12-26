namespace LibreWPF.Hosting;

/// <summary>
/// Thread-safe pluggable registry of <see cref="ILibreWpfBackendProvider"/> implementations.
/// Supports explicit provider selection, priority-based <see cref="LibreWpfBackendKind.Auto"/>
/// resolution, and environment variable overrides (<c>LIBREWPF_BACKEND</c>,
/// <c>LIBREWPF_WINDOW_BACKEND</c>, <c>LIBREWPF_RENDER_BACKEND</c>).
/// </summary>
public static class LibreWpfHostRegistry
{
    private static readonly object s_gate = new();
    private static readonly List<ILibreWpfBackendProvider> s_providers = new();
    private static LibreWpfBackendKind? s_selectedKind;
    private static string? s_selectedName;
    private static ILibreWpfBackendProvider? s_activeProvider;

    /// <summary>
    /// Gets the most recently resolved or explicitly activated provider, if any.
    /// </summary>
    public static ILibreWpfBackendProvider? ActiveProvider
    {
        get
        {
            lock (s_gate)
            {
                return s_activeProvider;
            }
        }
    }

    /// <summary>
    /// Registers a backend provider. Replaces any prior provider with the same <see cref="ILibreWpfBackendProvider.Name"/>.
    /// Disposing the returned token unregisters that specific provider instance.
    /// </summary>
    public static IDisposable RegisterProvider(ILibreWpfBackendProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(provider.Name))
        {
            throw new ArgumentException("Provider name must not be empty.", nameof(provider));
        }

        lock (s_gate)
        {
            for (int i = s_providers.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(s_providers[i], provider) ||
                    string.Equals(s_providers[i].Name, provider.Name, StringComparison.OrdinalIgnoreCase))
                {
                    s_providers.RemoveAt(i);
                }
            }

            s_providers.Add(provider);
        }

        return new ProviderRegistration(provider);
    }

    public static bool UnregisterProvider(ILibreWpfBackendProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (s_gate)
        {
            bool removed = s_providers.Remove(provider);
            if (removed && ReferenceEquals(s_activeProvider, provider))
            {
                s_activeProvider = null;
            }
            return removed;
        }
    }

    public static IReadOnlyList<ILibreWpfBackendProvider> GetRegisteredProviders()
    {
        lock (s_gate)
        {
            return s_providers.ToArray();
        }
    }

    /// <summary>
    /// Explicitly pins default provider resolution to the requested backend kind.
    /// </summary>
    public static void SelectProvider(LibreWpfBackendKind kind)
    {
        lock (s_gate)
        {
            s_selectedKind = kind == LibreWpfBackendKind.Auto ? null : kind;
            s_selectedName = null;
        }
    }

    /// <summary>
    /// Explicitly pins default provider resolution to the named provider.
    /// </summary>
    public static void SelectProvider(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException("Provider name must not be empty.", nameof(providerName));
        }

        lock (s_gate)
        {
            s_selectedName = providerName.Trim();
            s_selectedKind = null;
        }
    }

    public static void ClearSelection()
    {
        lock (s_gate)
        {
            s_selectedKind = null;
            s_selectedName = null;
        }
    }

    /// <summary>
    /// Resolves a registered backend provider using <paramref name="options"/> and
    /// environment variable overrides (<c>LIBREWPF_BACKEND</c>, <c>LIBREWPF_WINDOW_BACKEND</c>,
    /// <c>LIBREWPF_RENDER_BACKEND</c>), initializes it, and sets <see cref="ActiveProvider"/>.
    /// </summary>
    public static ILibreWpfBackendProvider Resolve(
        LibreWpfHostOptions? options = null,
        bool initialize = true,
        Func<string, string?>? getEnv = null)
    {
        if (TryResolve(options, out ILibreWpfBackendProvider? provider, initialize, getEnv) && provider is not null)
        {
            return provider;
        }

        LibreWpfHostOptions effective = (options ?? new LibreWpfHostOptions()).WithEnvironmentOverrides(getEnv);
        throw new InvalidOperationException(
            $"No registered LibreWPF backend provider matched request (Backend={effective.Backend}, WindowBackend={effective.WindowBackend}, RenderBackend={effective.RenderBackend}).");
    }

    /// <summary>
    /// Attempts to resolve a registered backend provider without throwing.
    /// </summary>
    public static bool TryResolve(
        LibreWpfHostOptions? options,
        out ILibreWpfBackendProvider? provider,
        bool initialize = true,
        Func<string, string?>? getEnv = null)
    {
        LibreWpfHostOptions effective = (options ?? new LibreWpfHostOptions()).WithEnvironmentOverrides(getEnv);

        ILibreWpfBackendProvider? chosen = null;
        lock (s_gate)
        {
            if (s_providers.Count == 0)
            {
                provider = null;
                return false;
            }

            // 1. Explicit backend kind in options or LIBREWPF_BACKEND env override wins.
            if (effective.Backend != LibreWpfBackendKind.Auto)
            {
                chosen = PickBestForKindLocked(effective.Backend);
            }
            // 2. Explicit name selection via SelectProvider(string).
            else if (!string.IsNullOrWhiteSpace(s_selectedName))
            {
                for (int i = s_providers.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(s_providers[i].Name, s_selectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        chosen = s_providers[i];
                        break;
                    }
                }
            }
            // 3. Explicit kind selection via SelectProvider(LibreWpfBackendKind).
            else if (s_selectedKind.HasValue)
            {
                chosen = PickBestForKindLocked(s_selectedKind.Value);
            }
            // 4. Auto selection: prefer available providers ordered by descending Priority.
            else
            {
                chosen = PickBestAutoLocked();
            }

            if (chosen is not null)
            {
                s_activeProvider = chosen;
            }
        }

        if (chosen is null)
        {
            provider = null;
            return false;
        }

        if (initialize)
        {
            chosen.Initialize(effective);
        }

        provider = chosen;
        return true;
    }

    /// <summary>
    /// Clears all registered providers and selection state (primarily for unit testing).
    /// </summary>
    public static void Reset()
    {
        lock (s_gate)
        {
            s_providers.Clear();
            s_selectedKind = null;
            s_selectedName = null;
            s_activeProvider = null;
        }
    }

    private static ILibreWpfBackendProvider? PickBestForKindLocked(LibreWpfBackendKind kind)
    {
        ILibreWpfBackendProvider? bestAvailable = null;
        ILibreWpfBackendProvider? bestRegistered = null;

        for (int i = 0; i < s_providers.Count; i++)
        {
            ILibreWpfBackendProvider candidate = s_providers[i];
            if (candidate.Kind != kind)
            {
                continue;
            }

            if (bestRegistered is null || candidate.Priority >= bestRegistered.Priority)
            {
                bestRegistered = candidate;
            }

            if (candidate.IsAvailable && (bestAvailable is null || candidate.Priority >= bestAvailable.Priority))
            {
                bestAvailable = candidate;
            }
        }

        return bestAvailable ?? bestRegistered;
    }

    private static ILibreWpfBackendProvider? PickBestAutoLocked()
    {
        ILibreWpfBackendProvider? bestAvailable = null;
        ILibreWpfBackendProvider? bestRegistered = null;

        for (int i = 0; i < s_providers.Count; i++)
        {
            ILibreWpfBackendProvider candidate = s_providers[i];
            if (bestRegistered is null || candidate.Priority > bestRegistered.Priority)
            {
                bestRegistered = candidate;
            }

            if (candidate.IsAvailable && (bestAvailable is null || candidate.Priority > bestAvailable.Priority))
            {
                bestAvailable = candidate;
            }
        }

        return bestAvailable ?? bestRegistered;
    }

    private sealed class ProviderRegistration : IDisposable
    {
        private ILibreWpfBackendProvider? _provider;

        public ProviderRegistration(ILibreWpfBackendProvider provider)
        {
            _provider = provider;
        }

        public void Dispose()
        {
            ILibreWpfBackendProvider? provider = Interlocked.Exchange(ref _provider, null);
            if (provider is not null)
            {
                UnregisterProvider(provider);
            }
        }
    }
}
