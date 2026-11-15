﻿[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace SharpWebRTC.Tests
{
    [TestClass]
    public static class TestAssembly
    {
        /// <summary>
        /// Threads enough for the tests that run at once: each blocks some of the pool's - TestOfferer's offer waits on its
        /// gathering - and .NET Framework's pool adds a thread but every half second or so, of which their ICE checks, of
        /// their deadlines, time out.
        /// </summary>
        [AssemblyInitialize]
        public static void Initialize(TestContext context)
        {
            System.Threading.ThreadPool.GetMinThreads(out int workers, out int ports);
            System.Threading.ThreadPool.SetMinThreads(System.Math.Max(workers, 64), System.Math.Max(ports, 64));
        }
    }
}
