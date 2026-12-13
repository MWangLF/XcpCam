using System;
using System.Linq;
using System.Reflection;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Physics;
using XcpCam.Core;

namespace XcpCam;

/// <summary>Owns physics control only for one GPose render. The external fix uses wall time.</summary>
internal sealed class RenderPhysics(IDalamudPluginInterface pi, ICommandManager commands, IGameInteropProvider interop, IPluginLog log)
{
    private const string PluginName = "HighFpsPhysicsPlugin";
    private const string Command = "/physics";

    public bool IsFixLoaded() => pi.InstalledPlugins.Any(p => p.InternalName == PluginName && p.IsLoaded);

    private PhysicsFixLease? FindFix()
    {
        if(!IsFixLoaded()) return null;
        if(!commands.Commands.TryGetValue(Command, out var info)) throw Unavailable();
        var handler = info.Handler;
        var assembly = handler.Method.Module.Assembly;
        if(assembly.GetName().Name != PluginName) throw Unavailable();
        // There is no status IPC. Resolve the live instance from its command, never from saved startup settings.
        var field = assembly.GetType(PluginName + ".Service")?.GetField("PhysicsModification", BindingFlags.Public | BindingFlags.Static);
        var instance = field?.GetValue(null) ?? throw Unavailable();
        var method = instance.GetType().GetMethod("GetStatus", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
        if(method == null || method.ReturnType != typeof(bool)) throw Unavailable();
        var status = method.CreateDelegate<Func<bool>>(instance);
        bool Current() => commands.Commands.TryGetValue(Command, out var current) && current.Handler == handler
            && ReferenceEquals(field!.GetValue(null), instance);
        return new PhysicsFixLease(() => Current() ? status() : null, enabled =>
        {
            if(!Current() || !commands.ProcessCommand(enabled ? "/physics on" : "/physics off")) throw Unavailable();
        });
    }

    private static InvalidOperationException Unavailable() => new(I18n.T("render.physics_conflict"));

    public Lease Acquire(RenderSchedule plan)
    {
        var lease = new Lease(FindFix(), log);
        try
        {
            lease.Start(plan, interop);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal sealed unsafe class Lease(PhysicsFixLease? fix, IPluginLog log) : IDisposable
    {
        private Hook<BoneSimulator.Delegates.Update>? _hook;
        private volatile bool _allow = true;
        private volatile bool _seen;
        private int _scheduled, _observed;
        private bool _disposed;

        internal void Start(RenderSchedule plan, IGameInteropProvider interop)
        {
            fix?.Suspend();
            log.Info($"Render physics: fix suspended={fix?.Suspended == true}, target=" +
                (plan.PhysicsTenths == 0 ? "native" : $"{plan.PhysicsTenths / 10.0:F1} Hz"));
            if(plan.PhysicsTenths == 0) return;
            var address = BoneSimulator.MemberFunctionPointers.Update;
            if(address == null) throw new InvalidOperationException(I18n.T("render.physics_unavailable"));
            _hook = interop.HookFromAddress<BoneSimulator.Delegates.Update>((nint)address, UpdateBone);
            _hook.Enable();
        }

        // Runs on native physics jobs. Every simulator sees the same decision for the entire tick.
        private void UpdateBone(BoneSimulator* simulator, BonePhysicsModule* module)
        {
            if(!_allow) return;
            _seen = true;
            _hook!.OriginalDisposeSafe(simulator, module);
        }

        public void Schedule(bool due)
        {
            fix?.Check();
            if(_hook == null) return;
            if(_seen) _observed++;
            _seen = false;
            _allow = due;
            if(due) _scheduled++;
        }

        public void Dispose()
        {
            if(_disposed) return;
            _disposed = true;
            _allow = true;
            try
            {
                if(_hook != null)
                {
                    _hook.Dispose();
                    log.Info($"Render physics: {_scheduled} ticks permitted, {_observed + (_seen ? 1 : 0)} with bone updates");
                }
            }
            finally
            {
                bool restore = fix?.Suspended == true;
                fix?.Dispose();
                if(restore) log.Info("Render physics: High FPS Physics Fix restored");
            }
        }
    }
}
