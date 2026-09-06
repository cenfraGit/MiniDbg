using Xunit;

namespace MiniDbg.Tests;

/// every test launches a real debugger against a real debuggee. running those in
/// parallel makes failures hard to attribute and leaves more strays behind, so the
/// whole suite is serialised.
[CollectionDefinition("debugger", DisableParallelization = true)]
public class DebuggerCollection : ICollectionFixture<DebuggerFixture>;

public sealed class DebuggerFixture : IDisposable
{
    public DebuggerFixture() => MiniDbgRunner.KillStrays();

    // a stray debugger holds a lock on dbgshim.dll and breaks the next build
    public void Dispose() => MiniDbgRunner.KillStrays();
}
