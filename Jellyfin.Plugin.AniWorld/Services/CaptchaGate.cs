using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.AniWorld.Services;

/// <summary>
/// Thrown when a site answers a provider link with its captcha gate instead of the hoster.
/// The gate lifts after a while; retrying right away only hits it again.
/// </summary>
public class CaptchaGateException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CaptchaGateException"/> class.
    /// </summary>
    public CaptchaGateException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Tracks the captcha gates of the sites. aniworld and s.to show theirs to an IP that opened many
/// hoster links in a short time and lift it after a while, so downloads wait instead of failing.
/// All downloads from a site share its gate: one of them re-checks it every few minutes and the
/// others continue as soon as it has lifted. A gate that lasts longer than the maximum wait looks
/// permanent (a flagged IP); downloads then fail right away.
/// </summary>
public class CaptchaGateTracker
{
    private readonly ConcurrentDictionary<string, Gate> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _recheckInterval;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _maxWait;

    /// <summary>
    /// Initializes a new instance of the <see cref="CaptchaGateTracker"/> class with the default timings.
    /// </summary>
    public CaptchaGateTracker()
        : this(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(90))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CaptchaGateTracker"/> class.
    /// </summary>
    /// <param name="recheckInterval">How often one waiting download re-checks a gate.</param>
    /// <param name="pollInterval">How often the other waiting downloads look whether it has lifted.</param>
    /// <param name="maxWait">How long a gate may last before it counts as permanent.</param>
    public CaptchaGateTracker(TimeSpan recheckInterval, TimeSpan pollInterval, TimeSpan maxWait)
    {
        _recheckInterval = recheckInterval;
        _pollInterval = pollInterval;
        _maxWait = maxWait;
    }

    /// <summary>Gets how often a gate is re-checked.</summary>
    public TimeSpan RecheckInterval => _recheckInterval;

    /// <summary>
    /// Returns once the caller may request a provider link from the site: the site has no gate, or
    /// the caller is the one to re-check it. Calls <paramref name="onWait"/> with the site's message
    /// before waiting.
    /// </summary>
    /// <returns>True when the caller had to wait.</returns>
    /// <exception cref="CaptchaGateException">The gate has lasted longer than the maximum wait.</exception>
    public async Task<bool> WaitAsync(string site, Action<string> onWait, CancellationToken cancellationToken)
    {
        var waited = false;
        while (_gates.TryGetValue(site, out var gate))
        {
            var now = DateTime.UtcNow;
            if (gate.RecheckAtUtc <= now)
            {
                // Due for a re-check: one caller makes it, the others keep waiting for its result.
                if (_gates.TryUpdate(site, gate with { RecheckAtUtc = now + _recheckInterval }, gate))
                {
                    return waited;
                }

                continue;
            }

            if (now - gate.FirstSeenUtc >= _maxWait)
            {
                throw new CaptchaGateException(
                    $"{gate.Message} It has not lifted for {_maxWait.TotalMinutes:0} minutes; "
                    + "route the plugin through a proxy (Proxy Server setting).");
            }

            if (!waited)
            {
                onWait(gate.Message);
                waited = true;
            }

            var untilRecheck = gate.RecheckAtUtc - now;
            await Task.Delay(untilRecheck < _pollInterval ? untilRecheck : _pollInterval, cancellationToken)
                .ConfigureAwait(false);
        }

        return waited;
    }

    /// <summary>
    /// Records that the site answered with its captcha gate.
    /// </summary>
    public void Record(string site, string message)
    {
        var now = DateTime.UtcNow;
        _gates.AddOrUpdate(
            site,
            _ => new Gate(now, now + _recheckInterval, message),
            (_, existing) => existing with { RecheckAtUtc = now + _recheckInterval });
    }

    /// <summary>
    /// Records that the site answered a provider link normally.
    /// </summary>
    /// <returns>True when that lifted a gate.</returns>
    public bool Clear(string site) => _gates.TryRemove(site, out _);

    private sealed record Gate(DateTime FirstSeenUtc, DateTime RecheckAtUtc, string Message);
}
