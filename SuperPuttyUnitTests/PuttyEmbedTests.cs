using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using SuperPutty;
using SuperPutty.Data;
using SuperPutty.Properties;
using SuperPutty.Utils;
using WeifenLuo.WinFormsUI.Docking;

namespace SuperPuttyUnitTests
{
    /// <summary>
    /// Runs real sessions in the putty-embed.dll built from the putty submodule, in the same tab
    /// (ctlPuttyPanel) the app uses, against a server on the loopback.  This is what has to stay
    /// green when the submodule moves to a newer PuTTY.
    ///
    /// The windows live on a desktop of their own, so nothing shows up or takes the focus on the
    /// machine running the tests, and keys are posted to the terminal rather than sent globally.
    /// </summary>
    [TestFixture, Category("PuttyEmbed")]
    public class PuttyEmbedTests
    {
        private const int TimeoutMs = 10000;

        private Form host;
        private DockPanel dock;
        private TcpListener server;
        private ctlPuttyPanel tab;
        private volatile string closed;     // what the tab was told when its session ended
        private volatile Exception uiError; // thrown on the UI thread, WinForms would show a dialog for it

        #region One UI thread for every test: the dll is bound to the first thread that calls it

        [OneTimeSetUp]
        public void StartUi()
        {
            // fails rather than skips, a skipped test would let a broken dll through
            Assert.That(PuttyEmbed.IsAvailable, Is.True, PuttyEmbed.DllPath +
                " is missing or lacks our exports; leave these tests out with --filter TestCategory!=PuttyEmbed");

            // the defaults, whatever this machine has saved: SuperXPuTTY's in memory only, PuTTY's by
            // giving this process an empty HKEY_CURRENT_USER
            using (RegistryKey hkcu = Registry.CurrentUser.CreateSubKey(TestKey, true, RegistryOptions.Volatile))
                Assert.That(RegOverridePredefKey(HKEY_CURRENT_USER, hkcu.Handle), Is.Zero);
            Settings.Default.UseEmbeddedTerminal = true;
            Settings.Default.PuttyDefaultParameters = "";
            Settings.Default.TabTextBehavior = nameof(frmSuperPutty.TabTextBehavior.Dynamic);

            Exception failure = null;
            using (var ready = new ManualResetEventSlim())
            {
                var ui = new Thread(() =>
                {
                    try
                    {
                        IntPtr desktop = CreateDesktop(RunName, IntPtr.Zero, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);
                        // a thread that owns a window cannot change desktop, and the STA has one: redo it there
                        CoUninitialize();
                        bool moved = desktop != IntPtr.Zero && SetThreadDesktop(desktop);
                        int error = Marshal.GetLastWin32Error();
                        CoInitialize(IntPtr.Zero);
                        if (!moved)
                            throw new System.ComponentModel.Win32Exception(error);

                        Application.ThreadException += (s, e) => uiError = e.Exception;
                        SuperPutty.SuperPuTTY.WindowEvents = new GlobalWindowEvents();      // SuperPuTTY.Initialize does this in the app
                        host = new Form { ClientSize = new Size(800, 600) };
                        dock = new DockPanel { Dock = DockStyle.Fill, Theme = new VS2015LightTheme(), DocumentStyle = DocumentStyle.DockingWindow };
                        host.Controls.Add(dock);
                        host.Shown += (s, e) => ready.Set();
                        Application.Run(host);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        ready.Set();
                    }
                }) { IsBackground = true };
                ui.SetApartmentState(ApartmentState.STA);
                ui.Start();
                Assert.That(ready.Wait(TimeoutMs), Is.True, "the UI thread did not start");
            }
            Assert.That(failure, Is.Null);
        }

        [OneTimeTearDown]
        public void StopUi()
        {
            host?.BeginInvoke(new Action(host.Close));
            RegOverridePredefKey(HKEY_CURRENT_USER, new SafeRegistryHandle(IntPtr.Zero, false));
            Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);
        }

        /// <summary>Run on the UI thread; a modal error box there fails the test instead of hanging it</summary>
        private T Ui<T>(Func<T> func)
        {
            IAsyncResult call = host.BeginInvoke(func);
            Assert.That(call.AsyncWaitHandle.WaitOne(TimeoutMs), Is.True, "the UI thread is stuck");
            T result = (T)host.EndInvoke(call);
            Assert.That(uiError, Is.Null);
            return result;
        }

        private void Ui(Action action)
        {
            Ui(() => { action(); return true; });
        }

        #endregion

        [SetUp]
        public void StartServer()
        {
            closed = null;
            uiError = null;
            tab = null;
            server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
        }

        [TearDown]
        public void CloseTab()
        {
            server?.Stop();
            if (tab != null)
                Ui(() => tab.Close());
        }

        /// <summary>Open a tab the way the app does, and return the server's end of its connection</summary>
        private NetworkStream Open(ConnectionProtocol proto)
        {
            Ui(() =>
            {
                tab = new ctlPuttyPanel(new SessionData
                {
                    SessionId = "embed test",
                    SessionName = "embed test",
                    Proto = proto,
                    Host = "127.0.0.1",
                    Port = ((IPEndPoint)server.LocalEndpoint).Port
                }, error => closed = error ? "error" : "ok");
                tab.Show(dock, DockState.Document);
            });
            var accept = server.AcceptTcpClientAsync();
            Assert.That(accept.Wait(TimeoutMs), Is.True, "PuTTY did not connect");
            NetworkStream stream = accept.Result.GetStream();
            stream.ReadTimeout = TimeoutMs;
            return stream;
        }

        private IntPtr Terminal { get { return Ui(() => tab.AppPanel.AppWindowHandle); } }

        private static void Send(Stream stream, string text)
        {
            stream.Write(Encoding.ASCII.GetBytes(text));
        }

        private static string Receive(Stream stream, int length)
        {
            var buffer = new byte[length];
            stream.ReadExactly(buffer);
            return Encoding.Latin1.GetString(buffer);
        }

        private void TypeOneAndEnter()
        {
            foreach (Keys key in new[] { Keys.D1, Keys.Enter })
            {
                long scan = (long)MapVirtualKey((uint)key, 0) << 16;
                NativeMethods.PostMessage(Terminal, WM_KEYDOWN, (IntPtr)key, (IntPtr)(scan | 1));
                NativeMethods.PostMessage(Terminal, WM_KEYUP, (IntPtr)key, unchecked((IntPtr)(int)(scan | 0xC0000001)));
            }
        }

        private Rectangle TerminalBounds()
        {
            return Ui(() =>
            {
                var r = new NativeMethods.RECT();
                NativeMethods.GetWindowRect(tab.AppPanel.AppWindowHandle, ref r);
                return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            });
        }

        private Rectangle PanelBounds()
        {
            return Ui(() => tab.AppPanel.RectangleToScreen(tab.AppPanel.ClientRectangle));
        }

        [Test]
        public void TheTerminalIsAFocusedChildWindowOfItsTab()
        {
            Open(ConnectionProtocol.Raw);

            Assert.That(Ui(() => tab.AppPanel.IsEmbedded), Is.True);
            Assert.That(Ui(() => NativeMethods.GetParent(tab.AppPanel.AppWindowHandle)), Is.EqualTo(Ui(() => tab.AppPanel.Handle)));
            Ui(() => tab.SetFocusToChildApplication("test"));       // what the app does when a tab is activated
            Assert.That(() => Ui(NativeMethods.GetFocus), Is.EqualTo(Terminal).After(TimeoutMs, 50));
        }

        [Test]
        public void TheTitleSentByTheServerLandsOnTheTab()
        {
            Send(Open(ConnectionProtocol.Raw), "\x1b]0;title from server\x07");

            Assert.That(() => Ui(() => tab.Text), Does.Contain("title from server").After(TimeoutMs, 50));
        }

        [Test]
        public void KeysReachTheServerExactlyOnce()
        {
            NetworkStream stream = Open(ConnectionProtocol.Raw);

            TypeOneAndEnter();

            // a key translated by both WinForms and PuTTY would come out as "11\r\n"
            Assert.That(Receive(stream, 3), Is.EqualTo("1\r\n"));
        }

        [Test]
        public void TheTerminalFillsItsTabAfterResizeAndDpiChange()
        {
            NetworkStream stream = Open(ConnectionProtocol.Raw);
            Rectangle before = PanelBounds();

            Ui(() => host.ClientSize = new Size(600, 400));
            Assert.That(PanelBounds(), Is.Not.EqualTo(before));
            Assert.That(TerminalBounds, Is.EqualTo(PanelBounds()).After(TimeoutMs, 50));

            Ui(() => tab.AppPanel.RefreshAfterDisplayChange());
            Assert.That(TerminalBounds(), Is.EqualTo(PanelBounds()));

            TypeOneAndEnter();
            Assert.That(Receive(stream, 3), Is.EqualTo("1\r\n"), "the session did not survive");
        }

        [Test]
        public void TheTabIsToldWhenTheServerHangsUp()
        {
            Open(ConnectionProtocol.Raw).Close();

            Assert.That(() => closed, Is.EqualTo("ok").After(TimeoutMs, 50));
        }

        [Test]
        public void ClosingTheTabHangsUp()
        {
            NetworkStream stream = Open(ConnectionProtocol.Raw);

            Ui(() => tab.Close());

            Assert.That(stream.ReadByte(), Is.EqualTo(-1));
            Ui(() => { });      // anything the closing tab queued has run by now
            Assert.That(closed, Is.Null, "the tab was closed by the user, not by its session");
        }

        [Test]
        public void TheTabMenuCommandsReachPutty()
        {
            Open(ConnectionProtocol.Raw);

            Ui(() => tab.SendPuttyCommand(0x0010));     // Event Log, see ctlPuttyPanel.Designer.cs

            Func<IntPtr> eventLog = () => Ui(() => FindWindow(null, "PuTTY Event Log"));
            Assert.That(() => eventLog(), Is.Not.EqualTo(IntPtr.Zero).After(TimeoutMs, 50));
            NativeMethods.PostMessage(eventLog(), WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        [TestCase(ConnectionProtocol.SSH, "SSH-2.0-PuTTY")]
        [TestCase(ConnectionProtocol.Telnet, "\xFF\xFB")]       // IAC WILL
        public void TheBackendsSpeakTheirProtocol(ConnectionProtocol proto, string greeting)
        {
            Assert.That(Receive(Open(proto), greeting.Length), Is.EqualTo(greeting));
        }

        [Test]
        public void ABadCommandLineIsReportedInsteadOfEndingTheProcess()
        {
            PuttyEmbed.TitleCallback onTitle = (ctx, title) => { };
            PuttyEmbed.ClosedCallback onClosed = (ctx, code) => { };

            string error = Ui(() =>
            {
                try
                {
                    PuttyEmbed.CreateSession(host.Handle, "-no-such-option", onTitle, onClosed);
                    return null;
                }
                catch (InvalidOperationException ex)
                {
                    return ex.Message;
                }
            });

            Assert.That(error, Does.Contain("no-such-option"));
            GC.KeepAlive(onTitle);
            GC.KeepAlive(onClosed);
        }

        // two runs at once must not see each other's windows
        private static readonly string RunName = "SuperXPuTTYTests" + Environment.ProcessId;
        private static readonly string TestKey = @"Software\" + RunName;
        private static readonly IntPtr HKEY_CURRENT_USER = unchecked((IntPtr)(int)0x80000001);

        [DllImport("advapi32.dll")]
        private static extern int RegOverridePredefKey(IntPtr key, SafeRegistryHandle newKey);

        private const uint GENERIC_ALL = 0x10000000;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devmode, uint flags, uint access, IntPtr security);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr desktop);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("ole32.dll")]
        private static extern int CoInitialize(IntPtr reserved);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint code, uint mapType);
    }
}
