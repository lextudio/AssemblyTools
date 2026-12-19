using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: TypeForwardedTo(typeof(System.Text.StringBuilder))]
[assembly: TypeForwardedTo(typeof(System.Environment))]
[module: SkipLocalsInit]

namespace RoundTripFixture
{
    public enum Color : byte { Red, Green, Blue }

    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
    public sealed class MAttribute : Attribute
    {
        public MAttribute() { }
        public MAttribute(Type type) { Type = type; }
        public MAttribute(object boxed) { Boxed = boxed; }
        public MAttribute(Color color, EventKeywords keywords) { C = color; K = keywords; }
        public EventKeywords K { get; set; }
        public Type? Type { get; }
        public object? Boxed { get; }
        public int[]? A { get; set; }
        public object? O { get; set; }
        public object? F;
        public DayOfWeek D { get; set; }
        public Color C;
        public Type[]? Types { get; set; }
        public object[]? Objects { get; set; }
        public string? S;
    }

    [M(typeof(List<int>), A = new[] { 1 }, O = 3, D = DayOfWeek.Friday)]
    [M((object?)null, O = null, F = null, A = null, Objects = new object[0])]
    [M(DayOfWeek.Monday, F = Color.Blue, C = Color.Green, O = DayOfWeek.Sunday)]
    [M(typeof(Dictionary<string, Color>.KeyCollection), Types = new[] { typeof(Color), typeof(int[]) }, S = null)]
    [M(7L, Objects = new object[] { 1, "a", Color.Red, typeof(Color) }, O = "text", F = new[] { 1, 2 })]
    [M(Color.Blue, (EventKeywords)5, K = (EventKeywords)(1L << 40))]
    public class Annotated { }

    // A base type that is nested, and therefore defined after the types deriving from it.
    public class Outer
    {
        public class Base { }
    }

    public class FromNested : Outer.Base { }

    public struct Boxed
    {
        public int Value;
    }

    public struct Inline
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public byte[] Bytes;
    }

    public class Events
    {
        [Event(1, Level = EventLevel.Error, Keywords = (EventKeywords)4)]
        public void Raise() { }

#pragma warning disable SYSLIB0003
        [System.Security.Permissions.SecurityPermission(System.Security.Permissions.SecurityAction.Demand, UnmanagedCode = true)]
        public void Demanding() { }
#pragma warning restore SYSLIB0003
    }

    public interface IHost
    {
        Action<string>? OnError { get; set; }

        [return: M]
        string Name();
    }

    public class Host : IHost, IComparable<string?>
    {
        public Action<string>? OnError { get; set; }
        public string Name() => "host";
        public int CompareTo(string? other) => 0;
    }

    public class G<[M] T> where T : class?, IDisposable?
    {
        public U Echo<[M] U>(U value) where U : IComparable<string?> => value;
    }

    public interface IShape<TSelf> where TSelf : IShape<TSelf>
    {
        static abstract TSelf Make();
        static virtual string Kind() => "default";
        string Hi() => "dim";
    }

    public class Sq : IShape<Sq>
    {
        public static Sq Make() => new Sq();
    }

    public record Pair(int Left, string? Right);

    public delegate TOut Mapper<in TIn, out TOut>(TIn value);

    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public struct Union
    {
        [FieldOffset(0)] public int Low;
        [FieldOffset(4)] public int High;
    }

    [ComImport, Guid("6B29FC40-CA47-1067-B31D-00DD010662DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IComThing
    {
        [PreserveSig]
        int Run([MarshalAs(UnmanagedType.BStr)] string text, [MarshalAs(UnmanagedType.Interface)] object other);

        [return: MarshalAs(UnmanagedType.VariantBool)]
        bool Check();
    }

    public class Marshaled
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public int[]? Arr;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string? Text;

        [return: MarshalAs(UnmanagedType.Bool)]
        [DllImport("k", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Pi([MarshalAs(UnmanagedType.LPWStr)] string s, [In, Out] byte[] b);

        [DllImport("kernel32", EntryPoint = "GetCurrentProcessId")]
        public static extern int ProcessId();
    }

    public class Annotations
    {
        private int _value = 42;
        public volatile int Volatile;
        public const long Big = 1L << 40;
        public event EventHandler? Changed;
        public int Init { get; init; }
        public (int x, string? y) Tup() => (1, null);
        public ref readonly int Rr() => ref _value;
        public dynamic? Dyn() => null;
        public int Optional(int a = 5, string? b = "b", Color c = Color.Blue, decimal d = 1.5m) => a;
        public bool Try([NotNullWhen(true)] out string? s, in int i, ref int r) { s = "s"; return true; }
        public IEnumerable<int> Numbers() { yield return 1; yield return 2; }
        public int this[int index] => index;
        public int[,] Grid(int[,][] cube) => new int[2, 3];
        public static Annotations operator +(Annotations a, Annotations b) => a;
    }

    internal static unsafe class Native
    {
        [UnmanagedCallersOnly]
        private static int Cb(int x) => x * 2;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int CbCdecl(int x) => x * 3;

        public static delegate*<int, int> Managed;
        public static delegate* unmanaged<int, int> Unmanaged;
        public static delegate* unmanaged[Cdecl]<int, int> Cdecl;
        public static delegate* unmanaged[Stdcall, SuppressGCTransition]<int, int> Combined;

        private static int Plus(int x) => x + 1;

        private static int Apply(delegate*<int, int> function, int x) => function(x);

        public static string Parameter() => Apply(&Plus, 41).ToString();

        public static string FunctionPointers()
        {
            Managed = &Plus;
            Unmanaged = &Cb;
            Cdecl = &CbCdecl;
            return $"{Managed(5)} {Unmanaged(5)} {Cdecl(5)}";
        }

        public static string Pinning()
        {
            var data = new[] { 1, 2, 3 };
            var sum = 0;
            fixed (int* p = data)
            {
                for (var i = 0; i < data.Length; i++) sum += p[i];
            }

            var buffer = stackalloc int[4];
            for (var i = 0; i < 4; i++) buffer[i] = i;
            fixed (char* c = "pin") sum += c[0];
            return (sum + buffer[3]).ToString();
        }
    }

    internal static class Varargs
    {
        private static string Va(__arglist)
        {
            var iterator = new ArgIterator(__arglist);
            var parts = new List<string>();
            while (iterator.GetRemainingCount() > 0)
            {
                var value = TypedReference.ToObject(iterator.GetNextArg());
                parts.Add(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
            }

            return string.Join(",", parts);
        }

        private static int Count(string prefix, __arglist) => new ArgIterator(__arglist).GetRemainingCount();

        public static string Run() => Va(__arglist(1, "a", 2.5)) + " " + Count("p", __arglist(1, 2)) + " " + Va(__arglist());
    }

    public class Holder<T>
    {
        public T? Item;
    }

    internal static class FieldTokens
    {
        // ldtoken of a field of a generic instance: a member reference, not a field definition.
        public static string Run()
        {
            Expression<Func<Holder<string>, string?>> expression = h => h.Item;
            return ((MemberExpression)expression.Body).Member.Name;
        }
    }

    internal static class Program
    {
        private static void Section(string name, Func<string> run)
        {
            string result;
            try
            {
                result = run();
            }
            catch (Exception ex)
            {
                result = ex.GetType().Name;
            }

            Console.WriteLine($"{name}: {result}");
        }

        private static string Describe(object? value) => value switch
        {
            null => "null",
            Array array => "[" + string.Join(",", array.Cast<object?>().Select(Describe)) + "]",
            _ => value.GetType().Name + ":" + value,
        };

        private static string Describe(CustomAttributeData data) =>
            data.AttributeType.Name + "(" +
            string.Join(";", data.ConstructorArguments.Select(a => a.ToString())) + "|" +
            string.Join(";", data.NamedArguments.Select(a => a.MemberName + "=" + a.TypedValue).OrderBy(s => s, StringComparer.Ordinal)) +
            ")";

        private static string Attributes(ICustomAttributeProvider provider) =>
            string.Join("+", provider.GetCustomAttributes(false).Select(a => a.GetType().Name).OrderBy(s => s, StringComparer.Ordinal));

        private static void Main()
        {
            Section("shapes", () =>
            {
                IShape<Sq> shape = new Sq();
                return shape.Hi() + " " + Kind<Sq>() + " " + Make<Sq>().GetType().Name;
            });
            Section("function pointers", Native.FunctionPointers);
            Section("pinning", Native.Pinning);
            Section("function pointer parameter", Native.Parameter);
            Section("nested base", () => new FromNested().GetType().BaseType!.FullName!);
            Section("unmanaged constraint", () => Size<long>().ToString());
            Section("typed reference", () =>
            {
                var boxed = new Boxed { Value = 7 };
                return typeof(Boxed).GetField("Value")!.GetValueDirect(__makeref(boxed))!.ToString()!;
            });
            Section("event", () => string.Join(" ",
                CustomAttributeData.GetCustomAttributes(typeof(Events).GetMethod("Raise")!).Select(Describe)));
            Section("inline array", () => Marshal.SizeOf<Inline>().ToString());
            Section("varargs", Varargs.Run);
            Section("generic field token", FieldTokens.Run);
            Section("forwarded", () => string.Join(",",
                typeof(Program).Assembly.GetForwardedTypes().Select(t => t.FullName).OrderBy(s => s, StringComparer.Ordinal)));
            Section("attributes", () => string.Join(" ", CustomAttributeData.GetCustomAttributes(typeof(Annotated))
                .Select(Describe).OrderBy(s => s, StringComparer.Ordinal)));
            Section("instantiated", () => string.Join(" ", typeof(Annotated).GetCustomAttributes<MAttribute>()
                .Select(a => string.Join("/", Describe(a.Boxed), Describe(a.O), Describe(a.F), a.C, a.D, Describe(a.A)))
                .OrderBy(s => s, StringComparer.Ordinal)));
            Section("return attributes", () => string.Join(" ",
                new[] { "Tup", "Rr", "Dyn" }.Select(n => n + "=" + Attributes(typeof(Annotations).GetMethod(n)!.ReturnTypeCustomAttributes)))
                + " Name=" + Attributes(typeof(IHost).GetMethod("Name")!.ReturnTypeCustomAttributes));
            Section("nullability", () =>
            {
                var context = new NullabilityInfoContext();
                var tup = context.Create(typeof(Annotations).GetMethod("Tup")!.ReturnParameter);
                var onError = context.Create(typeof(IHost).GetProperty("OnError")!);
                return tup.GenericTypeArguments[1].ReadState + " " + onError.ReadState;
            });
            Section("marshal", () => string.Join(" ",
                typeof(Marshaled).GetField("Arr")!.GetCustomAttribute<MarshalAsAttribute>()?.SizeConst,
                typeof(Marshaled).GetMethod("Pi")!.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value,
                typeof(Marshaled).GetMethod("Pi")!.GetParameters()[0].GetCustomAttribute<MarshalAsAttribute>()?.Value,
                Marshal.SizeOf<Union>()));
            Section("pinvoke", () => OperatingSystem.IsWindows() ? (Marshaled.ProcessId() == Environment.ProcessId).ToString() : "skipped");
            Section("members", () =>
            {
                var a = new Annotations { Init = 3 };
                a.Try(out var s, 1, ref a.Volatile);
                return $"{a.Init} {a.Rr()} {a.Tup().x} {a.Optional()} {s} {a.Numbers().Sum()} {a[4]} {a.Grid(new int[1, 1][]).Length} {new Pair(1, "r")} {Annotations.Big}";
            });
            Section("resource", () =>
            {
                using var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("RoundTripFixture.resource.txt")!);
                return reader.ReadToEnd();
            });
            Section("filters", () =>
            {
                var log = "";
                try
                {
                    try { throw new InvalidOperationException("x"); }
                    finally { log += "f"; }
                }
                catch (InvalidOperationException ex) when (ex.Message == "x") { log += "c"; }

                return log;
            });
        }

        private static unsafe int Size<T>() where T : unmanaged => sizeof(T);

        private static string Kind<T>() where T : IShape<T> => T.Kind();

        private static T Make<T>() where T : IShape<T> => T.Make();
    }
}
