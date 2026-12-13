[assembly: System.Reflection.AssemblyVersion("1.5.3.0")]
namespace Il2CppInterop.Runtime.InteropTypes { public class Il2CppObjectBase { public Il2CppObjectBase(System.IntPtr pointer) { } } }
namespace Il2CppInterop.Runtime
{
    public static class IL2CPP
    {
        public static System.IntPtr il2cpp_object_new(System.IntPtr klass) => default;
        public static System.IntPtr Il2CppObjectBaseToPtr(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase obj) => default;
    }
    public static class Il2CppClassPointerStore<T> { public static System.IntPtr NativeClassPtr; }
}
