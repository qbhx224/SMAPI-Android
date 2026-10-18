#if SMAPI_FOR_ANDROID
using System;
using System.Reflection;
using Force.DeepCloner;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Microsoft.Xna.Framework
{
    /// <summary>Desktop MonoGame keyboard event args shim for Android mod compatibility.</summary>
    public class InputKeyEventArgs : EventArgs
    {
        public readonly Keys Key;

        public InputKeyEventArgs(Keys key = Keys.None)
        {
            this.Key = key;
        }
    }
}

namespace StardewValley
{
    /// <summary>Desktop Stardew Valley keyboard event args shim for Android mod compatibility.</summary>
    public class KeyEventArgs : EventArgs
    {
        public Keys KeyCode { get; }

        public KeyEventArgs(Keys keyCode)
        {
            this.KeyCode = keyCode;
        }
    }
}

namespace StardewModdingAPI.AndroidRuntime.Compat.Shims
{
    /// <summary>IL and runtime shims for desktop-only platform APIs (DeepCloner, GameWindow key events, KeyboardInput).</summary>
    public static class PlatformApiShims
    {
        private static readonly MethodInfo DeepCloneMethod = AccessTools.Method(typeof(DeepClonerExtensions), nameof(DeepClonerExtensions.DeepClone));
        private static readonly MethodInfo DeepCloneToMethod = AccessTools.Method(typeof(DeepClonerExtensions), nameof(DeepClonerExtensions.DeepCloneTo));
        private static readonly MethodInfo ShallowCloneMethod = AccessTools.Method(typeof(DeepClonerExtensions), nameof(DeepClonerExtensions.ShallowClone));
        private static readonly MethodInfo ShallowCloneToMethod = AccessTools.Method(typeof(DeepClonerExtensions), nameof(DeepClonerExtensions.ShallowCloneTo));
        private static readonly MethodInfo IgnoreWindowKeyEventMethod = AccessTools.Method(typeof(PlatformApiShims), nameof(IgnoreWindowKeyEvent));

        private const string WindowAddKeyDown = "System.Void Microsoft.Xna.Framework.GameWindow::add_KeyDown(System.EventHandler`1<Microsoft.Xna.Framework.InputKeyEventArgs>)";
        private const string WindowRemoveKeyDown = "System.Void Microsoft.Xna.Framework.GameWindow::remove_KeyDown(System.EventHandler`1<Microsoft.Xna.Framework.InputKeyEventArgs>)";
        private const string WindowAddKeyUp = "System.Void Microsoft.Xna.Framework.GameWindow::add_KeyUp(System.EventHandler`1<Microsoft.Xna.Framework.InputKeyEventArgs>)";
        private const string WindowRemoveKeyUp = "System.Void Microsoft.Xna.Framework.GameWindow::remove_KeyUp(System.EventHandler`1<Microsoft.Xna.Framework.InputKeyEventArgs>)";

        internal static bool TryRewriteDeepCloner(MethodReference method, ModuleDefinition module, ILProcessor cil, Instruction instruction)
        {
            if (method is not GenericInstanceMethod generic)
                return false;

            MethodInfo? target = method.Name switch
            {
                nameof(DeepClonerExtensions.DeepClone) when generic.GenericArguments.Count == 1 => DeepCloneMethod,
                nameof(DeepClonerExtensions.DeepCloneTo) when generic.GenericArguments.Count == 2 => DeepCloneToMethod,
                nameof(DeepClonerExtensions.ShallowClone) when generic.GenericArguments.Count == 1 => ShallowCloneMethod,
                nameof(DeepClonerExtensions.ShallowCloneTo) when generic.GenericArguments.Count == 2 => ShallowCloneToMethod,
                _ => null
            };

            if (target is null)
                return false;

            GenericInstanceMethod rewritten = new(module.ImportReference(target));
            for (int i = 0; i < generic.GenericArguments.Count; i++)
                rewritten.GenericArguments.Add(module.ImportReference(generic.GenericArguments[i]));

            instruction.Operand = rewritten;
            return true;
        }

        internal static bool TryRewriteGameWindow(MethodReference method, ModuleDefinition module, ILProcessor cil, Instruction instruction)
        {
            if (method.FullName is not (WindowAddKeyDown or WindowRemoveKeyDown or WindowAddKeyUp or WindowRemoveKeyUp))
                return false;

            instruction.OpCode = OpCodes.Call;
            instruction.Operand = module.ImportReference(IgnoreWindowKeyEventMethod);
            return true;
        }

        public static void IgnoreWindowKeyEvent(GameWindow window, EventHandler<InputKeyEventArgs> handler)
        {
            // Android MonoGame GameWindow does not expose desktop KeyDown/KeyUp events;
            // consume both stack arguments cleanly without corrupting the evaluation stack.
        }

        internal static bool TryRewriteKeyboardInput(MethodReference method, ModuleDefinition module, ILProcessor cil, Instruction instruction)
        {
            if (!method.FullName.Contains("add_KeyDown", StringComparison.Ordinal)
                && !method.FullName.Contains("remove_KeyDown", StringComparison.Ordinal))
                return false;

            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
            return true;
        }

        public static void IgnoreKeyEventHandlerCtor(object sender, IntPtr ptr)
        {
            // No-op shim for desktop StardewValley.KeyEventHandler delegate constructor references.
        }
    }
}
#endif
