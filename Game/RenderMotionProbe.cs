using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;

namespace XcpCam;

/// <summary>Relative bone travel is a comparison aid, not a measurement of the physics solver's clock.</summary>
internal sealed class RenderMotionProbe(BoneSource bones, ITargetManager targets, IPluginLog log)
{
    private sealed class Point(string bone, string anchor)
    {
        public readonly string Bone = bone, Anchor = anchor;
        private Vector3? _lastStep, _lastOutput;
        private int _steps, _still, _frames;
        private double _travel;
        private float _maxMove, _maxHold;

        public void Sample(Vector3 offset, bool output)
        {
            if(output)
            {
                if(_lastStep is { } step) _maxHold = Math.Max(_maxHold, Vector3.Distance(offset, step));
                if(_lastOutput is { } previous)
                {
                    float move = Vector3.Distance(offset, previous);
                    _travel += move;
                    _maxMove = Math.Max(_maxMove, move);
                }
                _lastOutput = offset;
                _frames++;
            }
            else if(_lastStep is { } last)
            {
                if(Vector3.DistanceSquared(last, offset) < 1e-8f) _still++;
                _steps++;
            }
            _lastStep = offset;
        }

        public override string ToString() => $"{Bone} relative to {Anchor}: still steps={_still}/{_steps}, " +
            $"frames={_frames}, travel={_travel:F5}, peak/frame={_maxMove:F5}, peak during hold={_maxHold:F5}";
    }

    private readonly List<Point> _points = [];
    private nint _actor;
    private bool _disabled;

    public void Sample(bool output)
    {
        if(_disabled) return;
        try
        {
            var target = targets.GPoseTarget;
            if(target == null || target.Address == 0 || (_actor != 0 && _actor != target.Address))
            {
                _disabled = true;
                return;
            }
            if(_actor == 0)
            {
                _actor = target.Address;
                var names = bones.BoneNames(target);
                void Add(string prefix, string anchor)
                {
                    var bone = names.LastOrDefault(n => n.StartsWith(prefix, StringComparison.Ordinal));
                    if(bone != null && names.Contains(anchor)) _points.Add(new Point(bone, anchor));
                }
                Add("j_ex_h", "j_kao");
                Add("j_sk_", "j_kosi");
                if(_points.Count == 0) { _disabled = true; return; }
            }
            foreach(var point in _points)
            {
                if(bones.BoneWorld(target, point.Bone, out _) is { } pos && bones.BoneWorld(target, point.Anchor, out _) is { } anchor)
                    point.Sample(pos - anchor, output);
            }
        }
        catch(Exception ex)
        {
            _disabled = true;
            log.Warning(ex, "Render motion diagnostics unavailable");
        }
    }

    public void Report()
    {
        foreach(var point in _points) log.Info($"Render motion {point}");
    }
}
