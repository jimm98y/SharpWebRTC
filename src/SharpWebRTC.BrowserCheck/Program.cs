// SharpWebRTC
// Copyright (C) 2026 Lukas Volf
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SharpWebRTC.BrowserCheck
{
    /// <summary>
    /// A check of SharpWebRTC against a browser: a page served from this machine negotiates with a PeerConnection on this
    /// side over a WebSocket (the browser impolite, this side polite) and runs its scenarios: two videos with one payload
    /// type, a track this side adds mid-call and sends the browser's video back on, a video the browser stops, glare, and
    /// data channels from both sides. The page reports each check; if all of them pass, the exit code is 0.
    /// </summary>
    /// <remarks>
    /// <c>dotnet run -- edge|chrome|firefox</c> starts the browser headless with its own profile, which is deleted
    /// afterwards; <c>dotnet run -- none</c> prints the page's address so you can open it in a browser yourself.
    /// </remarks>
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            string browser = args.Length > 0 ? args[0].ToLowerInvariant() : "none";
            var timeout = TimeSpan.FromSeconds(args.Length > 1 ? int.Parse(args[1]) : 90);
            bool verbose = Array.IndexOf(args, "--verbose") >= 0;

            int port = FreePort();
            string url = $"http://localhost:{port}/";
            using var listener = new HttpListener();
            listener.Prefixes.Add(url);
            listener.Start();
            Console.WriteLine($"Serving {url}");

            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Serve(listener, result, verbose);

            Process process = null;
            string profile = null;
            if (browser != "none")
            {
                profile = Path.Combine(Path.GetTempPath(), "SharpWebRTC.BrowserCheck." + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(profile);
                process = Launch(browser, url, profile);
                Console.WriteLine($"Started {browser}, of the profile {profile}");
            }

            bool passed;
            using (var cts = new CancellationTokenSource(timeout))
            {
                var done = await Task.WhenAny(result.Task, Task.Delay(Timeout.Infinite, cts.Token).ContinueWith(_ => { }));
                passed = done == result.Task && result.Task.Result;
                if (done != result.Task)
                    Console.WriteLine($"FAILED: no result within {timeout.TotalSeconds} s");
            }

            if (process != null)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (Exception)
                {
                }
                StopProcessesOf(profile);
                DeleteProfile(profile);
            }
            listener.Stop();
            Console.WriteLine(passed ? "PASSED" : "FAILED");
            return passed ? 0 : 1;
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private static Process Launch(string browser, string url, string profile)
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programsX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            ProcessStartInfo start;
            switch (browser)
            {
                case "edge":
                case "chrome":
                    string path = browser == "edge"
                        ? Path.Combine(programsX86, "Microsoft", "Edge", "Application", "msedge.exe")
                        : Path.Combine(programs, "Google", "Chrome", "Application", "chrome.exe");
                    start = new ProcessStartInfo(path);
                    foreach (string arg in new[] { "--headless=new", "--no-first-run", "--no-default-browser-check", "--disable-extensions",
                        "--autoplay-policy=no-user-gesture-required", "--user-data-dir=" + profile, url })
                        start.ArgumentList.Add(arg);
                    break;
                case "firefox":
                    start = new ProcessStartInfo(Path.Combine(programs, "Mozilla Firefox", "firefox.exe"));
                    // its own profile, with autoplay allowed, although the page only plays muted video anyway
                    File.WriteAllText(Path.Combine(profile, "user.js"), "user_pref(\"media.autoplay.default\", 0);\nuser_pref(\"browser.shell.checkDefaultBrowser\", false);\n");
                    foreach (string arg in new[] { "-headless", "-no-remote", "-profile", profile, url })
                        start.ArgumentList.Add(arg);
                    break;
                default:
                    throw new ArgumentException($"Of no browser '{browser}': edge, chrome, firefox or none.");
            }
            start.UseShellExecute = false;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            var process = Process.Start(start);
            // its output is not needed, but is read so that the browser does not block on a full pipe
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            return process;
        }

        // stops the profile's processes that were not in the killed tree (on a new profile Firefox restarts itself and its
        // first process exits): those whose command line contains the profile's unique name, so no other browser is affected
        private static void StopProcessesOf(string profile)
        {
            string name = Path.GetFileName(profile);
            var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                $"Get-CimInstance Win32_Process | Where-Object {{ $_.CommandLine -like '*{name}*' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force }}" })
                start.ArgumentList.Add(arg);
            try
            {
                using var stop = Process.Start(start);
                stop.WaitForExit(15000);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"The processes of {profile} not stopped: {ex.Message}");
            }
        }

        private static void DeleteProfile(string profile)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    Directory.Delete(profile, recursive: true);
                    return;
                }
                catch (Exception)
                {
                    // the browser may still hold files open; wait a moment and retry
                    Thread.Sleep(500);
                }
            }
            Console.WriteLine($"The profile {profile} is left: delete it once the browser is gone.");
        }

        private static async Task Serve(HttpListener listener, TaskCompletionSource<bool> result, bool verbose)
        {
            string page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"));
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }
                if (context.Request.IsWebSocketRequest && context.Request.Url.AbsolutePath == "/ws")
                {
                    var socket = await context.AcceptWebSocketAsync(null);
                    _ = new Session(socket.WebSocket, result, verbose).RunAsync();
                }
                else if (context.Request.Url.AbsolutePath == "/")
                {
                    byte[] body = System.Text.Encoding.UTF8.GetBytes(page);
                    context.Response.ContentType = "text/html; charset=utf-8";
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                else
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                }
            }
        }
    }
}
