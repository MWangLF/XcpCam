using System;
using XcpCam.Core;

namespace XcpCam;

/// <summary>A null status means that the original command owner is gone. Never target its replacement.</summary>
internal sealed class PhysicsFixLease(Func<bool?> status, Action<bool> setEnabled) : IDisposable
{
    private bool _restore;
    public bool Suspended => _restore;

    public void Suspend()
    {
        var enabled = status() ?? throw Changed();
        if(!enabled) return;
        // A command may apply its change and then throw. Dispose checks the observed state first.
        _restore = true;
        setEnabled(false);
        Check();
    }

    public void Check()
    {
        if(status() != false) throw Changed();
    }

    public void Dispose()
    {
        if(!_restore) return;
        _restore = false;
        var enabled = status() ?? throw Changed();
        if(enabled) return;
        setEnabled(true);
        if(status() != true) throw new InvalidOperationException(I18n.T("render.physics_restore"));
    }

    private static InvalidOperationException Changed() => new(I18n.T("render.physics_conflict"));
}
