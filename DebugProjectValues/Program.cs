// fixture for the locals correctness tests. every method ends on a "bp:" line so the
// test can stop there and read what the debugger shows. values are fixed and known.

enum Color { Red, Green = 5, Blue }

[Flags] enum Perm { None = 0, Read = 1, Write = 2 }

struct Point { public int X; public int Y; }

struct Pair { public string Name; public Point At; }

record Account(string Name, int Age) { public string Tag { get; set; } = ""; }

class Node { public int Value; public Node? Next; }

class Base { public int BaseField = 7; }

class Derived : Base { public string DerivedField = "d"; }

class Program
{
    static int Main()
    {
        Primitives();
        Structs();
        Objects();
        Collections();
        Closures();
        Framework();
        Generic<int>(5, "g");
        Async().GetAwaiter().GetResult();
        return 0;
    }

    static void Primitives()
    {
        byte b = 200;
        sbyte sb = -5;
        short s = -1234;
        ushort us = 65000;
        int i = -42;
        uint ui = 4000000000;
        long l = -9000000000000;
        ulong ul = 18000000000000000000;
        float f = 1.5f;
        double d = 2.25;
        bool yes = true;
        char c = 'x';
        string text = "hi";
        string? none = null;
        string empty = "";
        decimal m = 12.34m;
        Color col = Color.Green;
        Perm perm = Perm.Read | Perm.Write;
        DateTime when = new DateTime(2020, 1, 2, 3, 4, 5);
        int? maybe = 9;
        int? nothing = null;
        Console.WriteLine("primitives");                                // bp:primitives
    }

    static void Structs()
    {
        Point p = new Point { X = 3, Y = 4 };
        Pair pair = new Pair { Name = "pq", At = new Point { X = 1, Y = 2 } };
        object boxed = 77;
        Console.WriteLine("structs");                                   // bp:structs
    }

    static void Objects()
    {
        Node list = new Node { Value = 1, Next = new Node { Value = 2 } };
        Node tail = list.Next;
        Node? missing = null;
        Base asBase = new Derived();
        int[] numbers = [5, 6, 7];
        int[][] jagged = [[1], [2, 3]];
        int[,] grid = new int[2, 2];
        string[] words = ["a", "b"];
        Account acct = new Account("Ada", 36) { Tag = "vip" };
        Console.WriteLine("objects");                                   // bp:objects
    }

    static void Collections()
    {
        List<int> list = [10, 20, 30];
        Dictionary<string, int> map = new() { ["one"] = 1 };
        Console.WriteLine("collections");                               // bp:collections
    }

    static void Framework()
    {
        TimeSpan span = new TimeSpan(1, 2, 3);
        Guid id = new Guid("11111111-2222-3333-4444-555555555555");
        DateTimeOffset stamp = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(1));
        HashSet<int> set = [1, 2, 3];
        Queue<int> queue = new();
        queue.Enqueue(1); queue.Enqueue(2); queue.Enqueue(3); queue.Dequeue(); queue.Enqueue(4); queue.Enqueue(5);
        Stack<int> stack = new();
        stack.Push(1); stack.Push(2); stack.Push(3);
        KeyValuePair<string, int> pair = new("k", 5);
        (int, string) tuple = (1, "a");
        Exception error = new InvalidOperationException("bad");
        Console.WriteLine("framework");                                 // bp:framework
    }

    static void Closures()
    {
        int captured = 11;
        Func<int, int> add = x => x + captured;
        int result = add(1);
        Console.WriteLine("closures");                                  // bp:closures
    }

    static void Generic<T>(T value, string label)
    {
        T copy = value;
        Console.WriteLine("generic");                                   // bp:generic
    }

    static async Task Async()
    {
        int before = 1;
        await Task.Delay(10);
        int after = before + 1;
        Console.WriteLine("async");                                     // bp:async
    }
}
