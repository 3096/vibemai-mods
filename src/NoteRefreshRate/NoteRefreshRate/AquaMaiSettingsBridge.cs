using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace NoteRefreshRate
{
    public interface IModSettingItem
    {
        int Sort { get; }
        string Name { get; }
        string Detail { get; }
        string GetOptionValue(int player);
        void AddOption(int player);
        void SubOption(int player);
        string GetSpriteFile(int player);
        bool GetIsLeftButtonActive(int player);
        bool GetIsRightButtonActive(int player);
        int GetOptionValueIndex(int player);
        int GetOptionMax(int player);
    }

    // Dynamically emits a lightweight wrapper implementing AquaMai.Core.Types.IPlayerSettingsItem
    // so NoteRefreshRate registers cleanly into Sinmai's native Option Select MOD tab without
    // requiring AquaMai.Core.dll as a compile-time dependency.
    internal static class AquaMaiSettingsBridge
    {
        static readonly object Sync = new object();
        static readonly Dictionary<Type, Type> ProxyCache = new Dictionary<Type, Type>();
        static ModuleBuilder _dynamicModule;

        public static bool TryRegister(IModSettingItem item, Action<string> logWarning)
        {
            try
            {
                Type managerType = FindType("AquaMai.Core.Helpers.GameSettingsManager");
                Type ifaceType = FindType("AquaMai.Core.Types.IPlayerSettingsItem");
                if (managerType == null || ifaceType == null)
                {
                    return false;
                }

                MethodInfo register = managerType.GetMethod(
                    "RegisterSetting",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { ifaceType },
                    null);
                if (register == null)
                {
                    if (logWarning != null) logWarning("AquaMai GameSettingsManager.RegisterSetting signature mismatch.");
                    return false;
                }

                object proxy = CreateProxy(ifaceType, item);
                register.Invoke(null, new[] { proxy });
                return true;
            }
            catch (Exception ex)
            {
                if (logWarning != null) logWarning("AquaMai settings registration failed: " + ex);
                return false;
            }
        }

        public static Type FindType(string fullName)
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                Type t = asms[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }

        static object CreateProxy(Type targetInterface, IModSettingItem inner)
        {
            if (targetInterface == null) throw new ArgumentNullException("targetInterface");
            if (!targetInterface.IsInterface) throw new ArgumentException("targetInterface must be an interface");
            if (inner == null) throw new ArgumentNullException("inner");

            Type proxyType;
            lock (Sync)
            {
                if (!ProxyCache.TryGetValue(targetInterface, out proxyType))
                {
                    proxyType = BuildProxyType(targetInterface);
                    ProxyCache[targetInterface] = proxyType;
                }
            }
            return Activator.CreateInstance(proxyType, new object[] { inner });
        }

        static Type BuildProxyType(Type targetInterface)
        {
            if (_dynamicModule == null)
            {
                var asmName = new AssemblyName("NoteRefreshRate.AquaMaiProxy");
                var asm = AppDomain.CurrentDomain.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
                _dynamicModule = asm.DefineDynamicModule("ProxyModule");
            }

            string typeName = "PlayerSettingsProxy_" + ProxyCache.Count;
            var tb = _dynamicModule.DefineType(
                typeName,
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object),
                new[] { targetInterface });

            var innerField = tb.DefineField(
                "_inner",
                typeof(IModSettingItem),
                FieldAttributes.Private | FieldAttributes.InitOnly);

            var ctor = tb.DefineConstructor(
                MethodAttributes.Public,
                CallingConventions.Standard,
                new[] { typeof(IModSettingItem) });
            var ctorIl = ctor.GetILGenerator();
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes));
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Ldarg_1);
            ctorIl.Emit(OpCodes.Stfld, innerField);
            ctorIl.Emit(OpCodes.Ret);

            Type sourceInterface = typeof(IModSettingItem);
            MethodInfo[] ifaceMethods = targetInterface.GetMethods();
            for (int i = 0; i < ifaceMethods.Length; i++)
            {
                MethodInfo targetMethod = ifaceMethods[i];
                ParameterInfo[] parameters = targetMethod.GetParameters();
                Type[] paramTypes = new Type[parameters.Length];
                for (int p = 0; p < parameters.Length; p++)
                {
                    paramTypes[p] = parameters[p].ParameterType;
                }

                MethodInfo sourceMethod = sourceInterface.GetMethod(targetMethod.Name, paramTypes);
                if (sourceMethod == null || sourceMethod.ReturnType != targetMethod.ReturnType)
                {
                    throw new MissingMethodException(
                        "AquaMai IPlayerSettingsItem method mismatch: " + targetMethod.Name);
                }

                MethodAttributes attrs = MethodAttributes.Public
                    | MethodAttributes.Virtual
                    | MethodAttributes.Final
                    | MethodAttributes.HideBySig
                    | MethodAttributes.NewSlot;
                if ((targetMethod.Attributes & MethodAttributes.SpecialName) != 0)
                {
                    attrs |= MethodAttributes.SpecialName;
                }

                var mb = tb.DefineMethod(targetMethod.Name, attrs, targetMethod.ReturnType, paramTypes);
                var il = mb.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, innerField);
                for (int p = 0; p < paramTypes.Length; p++)
                {
                    if (p == 0) il.Emit(OpCodes.Ldarg_1);
                    else if (p == 1) il.Emit(OpCodes.Ldarg_2);
                    else if (p == 2) il.Emit(OpCodes.Ldarg_3);
                    else il.Emit(OpCodes.Ldarg_S, (byte)(p + 1));
                }
                il.Emit(OpCodes.Callvirt, sourceMethod);
                il.Emit(OpCodes.Ret);
                tb.DefineMethodOverride(mb, targetMethod);
            }

            return tb.CreateType();
        }
    }
}
