using System;
using UnityEngine;
using ValheimVRMod.Utilities;

namespace UnityEngine
{
    static class Time
    {
        public static int frameCount;
    }

    static class Application
    {
        public static event Action onBeforeRender;

        public static void BeginRender() => onBeforeRender?.Invoke();
    }
}

static class Program
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void Main()
    {
        RenderPhase.Init();

        Time.frameCount = 10;
        Require(!RenderPhase.IsRenderPhase(), "A manual camera render before the render phase must not process the bow.");
        Application.BeginRender();
        Require(RenderPhase.IsRenderPhase(), "The bow must process input after onBeforeRender.");
        Require(RenderPhase.IsRenderPhase(), "Subsequent normal cameras must retain existing bow behavior.");

        Time.frameCount = 11;
        Require(!RenderPhase.IsRenderPhase(), "The previous frame's render phase must not admit early callbacks.");
        Application.BeginRender();
        Require(RenderPhase.IsRenderPhase(), "The bow must process input in the next render phase.");

        int lastFrame = -1;
        Time.frameCount = 12;
        Require(RenderPhase.ShouldRun(ref lastFrame), "Existing callers still run during early manual renders.");
        Application.BeginRender();
        Require(RenderPhase.ShouldRun(ref lastFrame), "Existing callers still run once during the render phase.");
        Require(!RenderPhase.ShouldRun(ref lastFrame), "Existing callers still skip repeated normal renders.");

        var buffer = new BowReleaseBuffer();
        buffer.Capture(true, true);
        buffer.Capture(true, false);
        Require(buffer.Consume(false), "A release during an early camera render must survive a skipped render frame.");
        Require(!buffer.Consume(false), "A buffered release must be consumed only once.");
        buffer.Capture(false, true);
        Require(!buffer.Consume(false), "Releases while not drawing must not trigger a later shot.");
        Require(buffer.Consume(true), "A normal render-phase release must still trigger a shot.");
        Require(!buffer.Consume(false), "A normal release must not remain buffered.");
        Console.WriteLine("PASS: bow render-phase gate, deferred releases, and existing per-frame behavior.");
    }
}
