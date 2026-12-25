// NavigationEngine, the slide after a stop (2026-12-15, Crystalline 0x00C7 on Mattekar).
//
// A stop doesn't take hold at once: the character ran on 0.7 to 1.6 m past the point it turned at (5 m/s), into the wall beside
// the corner, and from there at the next point along that wall: 8 of the 12 snags of three laps. How long it runs on is
// measured at every stop, so each client and run speed gets its own; a client that stops at once measures next to nothing, and
// nothing changes there. A point with a sharp turn after it is then left that much sooner, so that the slide ends on it.

using System;
using RynthCore.Plugin.RynthAi.LegacyUi;

namespace RynthCore.Plugin.RynthAi;

internal sealed partial class NavigationEngine
{
    private const long   SlideStillMs = 80;     // no movement this long: it stands
    private const double SlideMinSec = 0.04, SlideMaxSec = 0.4;

    private double _slideSec;                   // how long it runs on after a stop, measured
    private double _runYdPerSec;
    private long   _runSince;                   // when forward was last pressed
    private double _slideNs = double.NaN, _slideEw;   // the last position, and when it last moved
    private long   _slideMovedAt;
    private double _slideFromNs, _slideFromEw, _slideFromSpeed;   // where it was told to stop, and how fast it ran
    private long   _slideStopAt;                // 0: no stop being measured

    /// <summary>Every tick with a position: the run speed, and the slide once it stands again.</summary>
    private void NoteSlide(double ns, double ew)
    {
        long now = Now;
        double step = double.IsNaN(_slideNs) ? double.MaxValue : NavYd(ns - _slideNs, ew - _slideEw);
        long ms = now - _slideMovedAt;
        if (step > 5.0) { (_slideNs, _slideEw, _slideMovedAt, _slideStopAt, _runYdPerSec) = (ns, ew, now, 0, 0.0); return; }
        if (step >= 0.01)
        {
            if (_isMovingForward && ms is > 0 and < 250) _runYdPerSec += (step * 1000.0 / ms - _runYdPerSec) * 0.3;
            (_slideNs, _slideEw, _slideMovedAt) = (ns, ew, now);
            return;
        }
        if (_slideStopAt == 0 || ms < SlideStillMs || now - _slideStopAt < SlideStillMs) return;
        double sec = Math.Clamp(NavYd(ns - _slideFromNs, ew - _slideFromEw) / _slideFromSpeed, 0.0, SlideMaxSec);
        _slideSec += (sec - _slideSec) * (_slideSec == 0.0 ? 1.0 : 0.3);
        _slideStopAt = 0;
    }

    /// <summary>Forward was let go: the slide is measured from here.</summary>
    private void SlideStopped()
    {
        if (!_isMovingForward || _runYdPerSec < 1.0 || double.IsNaN(_slideNs)) return;
        (_slideFromNs, _slideFromEw, _slideFromSpeed, _slideStopAt) = (_slideNs, _slideEw, _runYdPerSec, Now);
    }

    /// <summary>
    /// The distance (yd) to <paramref name="pt"/> that counts for leaving it: when the way on to <paramref name="next"/> turns so
    /// sharply that the character stops for it, from where the slide would end. <paramref name="atNs"/>/<paramref name="atEw"/>: that spot.
    /// </summary>
    private double DistWithSlide(NavPoint pt, NavPoint? next, double ns, double ew, out double atNs, out double atEw)
    {
        (atNs, atEw) = (ns, ew);
        double dNs = pt.NS - ns, dEw = pt.EW - ew, dist = NavYd(dNs, dEw);
        if (!_isMovingForward || _slideSec < SlideMinSec || dist < 0.05 || next == null || ReferenceEquals(next, pt)) return dist;
        double turn = Math.Abs(Math.Atan2(next.EW - pt.EW, next.NS - pt.NS) - Math.Atan2(dEw, dNs)) * 180.0 / Math.PI;
        if (turn > 180.0) turn = 360.0 - turn;
        if (turn <= TurnEnterNow) return dist;
        double sec = Math.Min(_slideSec, (Now - _runSince) / 1000.0);   // just set off: no longer a slide than it has run
        double t = Math.Min(1.0, sec * _runYdPerSec / dist);
        (atNs, atEw) = (ns + dNs * t, ew + dEw * t);
        return dist * (1.0 - t);
    }
}
