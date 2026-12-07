// fixture for the minidbg integration tests.
// the "bp:" marker comments are resolved to line numbers by the test helper, so tests
// never hardcode line numbers and edits here do not silently break them.

class Address
{
    public string City = "";
    public int Zip;
}

class Person
{
    public string Name = "";
    public int Age;
    public Address? Home;
    public int[] Scores = [];

    public override string ToString() => $"{Name} ({Age})";
}

static class Program
{
    static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "default";
        return mode switch
        {
            "hang" => RunHang(),
            "threads" => RunThreads(),
            "crash" => RunCrash(), "gc" => RunGc(), "alloc" => RunAlloc(),   // one line so the lines below keep their numbers
            _ => RunDefault(),
        };
    }

    static int RunDefault()
    {
        string name = "Developer";
        int total = Counter(name);                                  // bp:call-counter

        Person person = MakePerson();
        Console.WriteLine($"person = {person}");                    // bp:after-person

        int[] numbers = [10, 20, 30, 40];
        List<string> words = ["alpha", "beta", "gamma"];
        Person? missing = null;
        Console.WriteLine($"nums={numbers.Length} words={words.Count} missing={missing is null}");

        int depth = Outer(3);
        Console.WriteLine($"depth = {depth}");

        string caught = TryFail();
        Console.WriteLine($"caught = {caught}");

        Console.WriteLine($"total = {total}");
        return 0;
    }

    static int Counter(string username)
    {                                                               // bp:counter-entry
        int sum = 0;
        for (int i = 1; i <= 3; i++)                                // bp:loop-header
        {                                                           // bp:loop-brace
            sum += i;                                               // bp:loop-body
            Console.WriteLine($"Hello {username}, count: {i}");
        }
        return sum;
    }

    static Person MakePerson()
    {
        Person p = new Person
        {
            Name = "Ada",
            Age = 36,
            Home = new Address { City = "London", Zip = 12345 },
            Scores = [7, 8, 9],
        };
        return p;                                                   // bp:make-person
    }

    // three frames deep so backtrace and frame navigation have something real to walk
    static int Outer(int n)
    {
        int fromMiddle = Middle(n);
        return fromMiddle + 1;
    }

    static int Middle(int n)
    {
        int fromInner = Inner(n);                                   // bp:middle-call
        return fromInner + 1;
    }

    static int Inner(int n)
    {
        int deepest = n * 2;
        return deepest;                                             // bp:inner
    }

    static string TryFail()
    {
        try
        {
            Boom();
            return "not reached";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;                                      // bp:catch
        }
    }

    static void Boom()
    {
        throw new InvalidOperationException("boom from Boom()");     // bp:throw
    }

    // unhandled, for testing that the debugger stops instead of losing the process
    static int RunCrash()
    {
        int denominator = 0;
        return 42 / denominator;                                    // bp:crash
    }

    // never returns on its own; used to test breaking in with ctrl+c
    static int RunHang()
    {
        long spins = 0;
        while (true)
        {
            spins++;                                                // bp:hang-body
            Thread.Sleep(50);
        }
    }

    // about 40 seconds of steady garbage with a growing live set, so the memory panel has
    // something to show: gen0 collections all the time, gen1 and gen2 now and then, and a
    // large array every few seconds for the loh column
    static int RunAlloc()
    {
        var keep = new List<byte[]>();
        var end = DateTime.UtcNow.AddSeconds(40);
        for (var round = 1; DateTime.UtcNow < end; round++)
        {
            for (var i = 0; i < 2000; i++) _ = new byte[1000];
            if (round % 5 == 0) keep.Add(new byte[200_000]);
            if (round % 10 == 0) GC.Collect(1);
            if (round % 25 == 0) GC.Collect(2);
            Thread.Sleep(100);
        }
        GC.KeepAlive(keep);
        return 0;
    }

    // forces collections and allocations for the gc tests. the monitor needs a moment to
    // connect before the work and a moment to drain after it, hence the sleeps.
    static int RunGc()
    {
        Thread.Sleep(2000);
        var keep = new List<byte[]>();
        for (var i = 0; i < 4000; i++) keep.Add(new byte[5000]);
        GC.Collect(0);
        GC.Collect(2);
        GC.KeepAlive(keep);
        // the runtime's own counts, which the gc tests compare the debugger's numbers against
        Console.WriteLine($"gc-counts {GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)}");
        Thread.Sleep(1500);
        return 0;
    }

    // joined so ordering stays deterministic for assertions
    static int RunThreads()
    {
        int result = 0;
        Thread worker = new Thread(() => { result = Worker(21); });
        worker.Name = "minidbg-worker";
        worker.Start();
        worker.Join();
        Console.WriteLine($"worker result = {result}");
        return 0;
    }

    static int Worker(int seed)
    {
        int doubled = seed * 2;
        return doubled;                                             // bp:worker
    }
}
