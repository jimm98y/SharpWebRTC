﻿[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace SharpWebRTC.Tests
{
    [TestClass]
    public static class TestAssembly
    {
        /// <summary>
        /// Enough threads for the tests that run at once: each blocks some of the pool's threads (TestOfferer's offer waits
        /// for its gathering), and the .NET Framework pool adds only one thread every half second or so, so without this the
        /// tests' ICE checks run past their deadlines and time out.
        /// </summary>
        [AssemblyInitialize]
        public static void Initialize(TestContext context)
        {
            System.Threading.ThreadPool.GetMinThreads(out int workers, out int ports);
            System.Threading.ThreadPool.SetMinThreads(System.Math.Max(workers, 64), System.Math.Max(ports, 64));
        }
    }
}
