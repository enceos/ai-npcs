using Barotrauma;
using System;
using MoonSharp.Interpreter;

namespace AI_NPCs {
    partial class AppendLuaClrConverters : IAssemblyPlugin {
        public void Initialize()
        {
            RegisterItemFloatHandler();
        }

        public void OnLoadCompleted()
        {
        }
 
        public void PreInitPatching()
        {
        }
 
        public void Dispose()
        {
        }

        public static void RegisterItemFloatHandler()
        {
            // Converts a Lua function -> System.Func<Item, float>
            Script.GlobalOptions.CustomConverters.SetScriptToClrCustomConversion(
                DataType.Function,
                typeof(Func<Item, float>),
                v =>
                {
                    Closure f = v.Function;

                    return (Func<Item, float>)((Item item) =>
                    {
                        // Call Lua closure. The Lua function MUST return a number.
                        DynValue ret = f.Call(UserData.Create(item));

                        // ret.Number is valid when Lua returned a number
                        return (float)ret.Number;
                    });
                }
            );
        }
    }
}
