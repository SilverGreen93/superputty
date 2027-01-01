/*
 * Copyright (c) 2009 Jim Radford http://www.jimradford.com
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions: 
 * 
 * The above copyright notice and this permission notice shall be included in
 * all copies or substantial portions of the Software.
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
 * THE SOFTWARE.
 */

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Forms;
using WeifenLuo.WinFormsUI.Docking;
using System.IO;
using log4net;
using System.Configuration;
using System.Collections.Generic;
using SuperPutty.Utils;
using System.Text;
using DarkModeForms;

namespace SuperPutty
{
    public delegate void PuttyClosedCallback(bool error);

    public class ApplicationPanel : System.Windows.Forms.Panel
    {
        #region Private Member Variables

        private static readonly ILog Log = LogManager.GetLogger(typeof(ApplicationPanel));

        private static bool RefocusOnVisChanged = Convert.ToBoolean(ConfigurationManager.AppSettings["SuperPuTTY.RefocusOnVisChanged"] ?? "True");
        private static bool LoopWaitForHandle = Convert.ToBoolean(ConfigurationManager.AppSettings["SuperPuTTY.LoopWaitForHandle"] ?? "True");
        private static int ClosePuttyWaitTimeMs = Convert.ToInt32(ConfigurationManager.AppSettings["SuperPuTTY.ClosePuttyWaitTimeMs"] ?? "100");
        private static string ActivatorTypeName = ConfigurationManager.AppSettings["SuperPuTTY.ActivatorTypeName"] ?? typeof(KeyEventWindowActivator).FullName;

        private Process m_Process;
        private bool m_Created = false;
        private IntPtr m_AppWin;
        private bool b_AppWinFinal = true;
        private System.ComponentModel.BackgroundWorker bgWinTracker;
        private List<IntPtr> m_hWinEventHooks = new List<IntPtr>();
        private List<NativeMethods.WinEventDelegate> lpfnWinEventProcs = new List<NativeMethods.WinEventDelegate>();
        private WindowActivator m_windowActivator = null;
        private SuperPutty.Data.ConnectionProtocol proto;

        // Embedded PuTTY (putty-embed.dll): the terminal is our own child window
        private bool m_Embedded;
        private bool m_Closing;
        private bool m_SessionClosed;         // terminal window destroyed, ignore later callbacks
        private PuttyEmbed.TitleCallback m_OnTitle;   // also parked in m_EmbeddedCallbacks
        private PuttyEmbed.ClosedCallback m_OnClosed;

        // The DLL stores raw pointers to these callbacks and calls them from its own windows.
        // The marshaler only keeps a delegate alive for the duration of the call that passes it,
        // so a session whose panel has been collected would call back into a freed delegate and
        // take the process down. Park them here until the panel is disposed, which is after the
        // terminal window is gone and on_closed has run (WM_DESTROY in the DLL, its last call).
        // Only ever touched from the UI thread, like the callbacks themselves.
        private static readonly List<object> m_EmbeddedCallbacks = new List<object>();

        internal PuttyClosedCallback m_CloseCallback;

        /// <summary>Set the name of the application executable to launch</summary>
        [Category("Data"), Description("The path/file to launch"), DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationName { get; set; }

        [Category("Data"), Description("The parameters to pass to the application being launched"),
        DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationParameters { get; set; }

        [Category("Data"), Description("The starting directory for the putty shell.  Relevant only to cygterm sessions"),
DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApplicationWorkingDirectory { get; set; }

        public IntPtr AppWindowHandle { get { return this.m_AppWin; } }

        /// <summary>true if the terminal runs in-process as a child window (no external process)</summary>
        public bool IsEmbedded { get { return this.m_Embedded; } }
        
        [Category("Behavior")]
        [Description("Specifies whether the application should be closed with WM_DESTROY instead of WM_CLOSE.")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool ApplicationCloseWithDestroy { get; set; }

        #endregion

        public ApplicationPanel(SuperPutty.Data.ConnectionProtocol proto)
        {
            this.ApplicationName = "";
            this.ApplicationParameters = "";
            this.ApplicationWorkingDirectory = "";
            this.proto = proto;
            this.bgWinTracker = new System.ComponentModel.BackgroundWorker();
            this.bgWinTracker.WorkerSupportsCancellation = true;

            this.Disposed += new EventHandler(ApplicationPanel_Disposed);
            SuperPuTTY.LayoutChanged += new EventHandler<Data.LayoutChangedEventArgs>(SuperPuTTY_LayoutChanged);

            // setup up the hook to watch for all EVENT_SYSTEM_FOREGROUND events system wide

            string typeName = string.IsNullOrEmpty(SuperPuTTY.Settings.WindowActivator) ? ActivatorTypeName : SuperPuTTY.Settings.WindowActivator;
            this.m_windowActivator = (WindowActivator)Activator.CreateInstance(Type.GetType(typeName));
            //this.m_windowActivator = new SetFGCombinedWindowActivator();
            SuperPuTTY.Settings.SettingsSaving += Settings_SettingsSaving;
            // same test as OnVisibleChanged, so a panel that embeds PuTTY never subscribes:
            // its terminal is our own child window, there is no Alt+Tab switch to follow
            if (!PuttyEmbed.SupportsEmbedded(this.proto))
            {
                SuperPuTTY.WindowEvents.SystemSwitch += new EventHandler<GlobalWindowEventArgs>(OnSystemSwitch);
            }
        }

        void Settings_SettingsSaving(object sender, CancelEventArgs e)
        {
            this.UpdateTitle();
        }

        void ApplicationPanel_Disposed(object sender, EventArgs e)
        {
            this.Disposed -= new EventHandler(ApplicationPanel_Disposed);
            SuperPuTTY.LayoutChanged -= new EventHandler<Data.LayoutChangedEventArgs>(SuperPuTTY_LayoutChanged);
            SuperPuTTY.Settings.SettingsSaving -= Settings_SettingsSaving;
            SuperPuTTY.WindowEvents.SystemSwitch -= new EventHandler<GlobalWindowEventArgs>(OnSystemSwitch);
            this.m_hWinEventHooks.ForEach(delegate(IntPtr hook) {
                NativeMethods.UnhookWinEvent(hook);
            });
            this.m_hWinEventHooks.Clear();
            this.lpfnWinEventProcs.Clear();

            if (this.m_Embedded)
            {
                // OnHandleDestroyed has already destroyed the terminal window, so the DLL has
                // made its last callback (on_closed) and will not use these pointers again.
                m_EmbeddedCallbacks.Remove(this.m_OnTitle);
                m_EmbeddedCallbacks.Remove(this.m_OnClosed);
                this.m_OnTitle = null;
                this.m_OnClosed = null;
            }
        }

        void SuperPuTTY_LayoutChanged(object sender, Data.LayoutChangedEventArgs e)
        {
            // move 1x after we're done loading
            this.MoveWindow("LayoutChanged");
        }

        public void RefreshAppWindow()
        {
            this.MoveWindow("RefreshWindow");
        }

        /// <summary>
        /// After a resolution or DPI change (e.g. an RDP reconnect from another client):
        /// refit the window and have the embedded PuTTY reload its fonts, in case
        /// Windows skipped the DPI message for our window tree.
        /// </summary>
        public void RefreshAfterDisplayChange()
        {
            if (!this.ExternalProcessCaptured)
                return;
            if (!this.Visible)
            {
                // Nothing to refit while hidden; redo this when the tab is shown.
                m_DisplayChangePending = true;
                return;
            }
            m_DisplayChangePending = false;
            this.MoveWindow("DisplayChange");
            if (m_Embedded)
            {
                // Embedded PuTTY runs on this thread, so this is a plain synchronous call
                // (no cross-process hang risk). PuTTY reloads its fonts at the window's DPI.
                NativeMethods.SendMessage(m_AppWin, WM_DPICHANGED_AFTERPARENT, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private const uint WM_DPICHANGED_AFTERPARENT = 0x02E3;
        // a display change happened while this tab was hidden
        private bool m_DisplayChangePending;

        private void MoveWindow(string src)
        {
            // if there is more than one screen and we're maximizing the window on the non-primary screen
            // and the non-primary screen has greater resolution than the primary, do an extra move window
            if (Screen.AllScreens.Length > 1 && SuperPuTTY.MainForm?.WindowState == FormWindowState.Maximized)
            {
                Screen screen = Screen.FromControl(this);
                Screen primary = Screen.PrimaryScreen;
                int screenArea = screen.WorkingArea.Height * screen.WorkingArea.Width;
                int primaryArea = primary.WorkingArea.Height * primary.WorkingArea.Width;
                if (screen != primary && screenArea > primaryArea)
                {
                    this.MoveWindow("2ndScreenFix", 0, 1);
                }
            }
            MoveWindow(src, 0, 0);
        }

        // size the hosted window was last placed at, used to avoid redundant moves (each one
        // makes a VNC viewer re-layout and visibly shift its content)
        private System.Drawing.Size m_LastMoveSize = System.Drawing.Size.Empty;

        /// <summary>
        /// VNC tabs: re-place and focus the viewer with its painting suspended, then repaint once
        /// the geometry is final. The move is always done (it is what resets the viewer's
        /// scroll offset), but the user never sees the intermediate states.
        /// </summary>
        private void StabilizeAndShowVnc(string caller)
        {
            if (!this.ExternalProcessCaptured || !this.Visible || this.IsDisposed)
            {
                return;
            }
            IntPtr wnd = m_AppWin;
            if (m_VncSettleTimer == null)
            {
                // The viewer re-lays itself out asynchronously after the first move (DPI scaling),
                // so place it again once it has settled, and only then let it paint.
                m_VncSettleTimer = new System.Windows.Forms.Timer { Interval = VncSettleMs };
                m_VncSettleTimer.Tick += delegate
                {
                    m_VncSettleTimer.Stop();
                    if (this.IsDisposed || !this.ExternalProcessCaptured) { return; }
                    this.EndVncStabilize(true);
                };
            }
            if (!m_VncRedrawOff)
            {
                NativeMethods.SendMessage(wnd, (uint)NativeMethods.WM.SETREDRAW, 0, 0);
                m_VncRedrawOff = true;
            }
            this.MoveWindow("StabilizeVnc");
            this.ReFocusPuTTY(caller);
            m_VncSettleTimer.Stop();
            m_VncSettleTimer.Start();
        }

        // delay before the second placement/repaint of a VNC tab; lower = snappier, too low = clipped image
        private static readonly int VncSettleMs = Math.Max(10, Convert.ToInt32(ConfigurationManager.AppSettings["SuperPuTTY.VncSettleMs"] ?? "50"));
        private System.Windows.Forms.Timer m_VncSettleTimer;
        private bool m_VncRedrawOff;

        private void EndVncStabilize(bool moveAgain)
        {
            if (this.Visible && moveAgain)
            {
                this.MoveWindow("StabilizeVnc2");
            }
            if (m_VncRedrawOff && this.m_AppWin != IntPtr.Zero)
            {
                NativeMethods.SendMessage(m_AppWin, (uint)NativeMethods.WM.SETREDRAW, 1, 0);
                // repaint the viewer and ALL its child controls (toolbar, scrollbars, ...) right now,
                // otherwise they only paint when the mouse hovers over them
                NativeMethods.RedrawWindow(m_AppWin, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.RDW_INVALIDATE | NativeMethods.RDW_ERASE | NativeMethods.RDW_FRAME
                    | NativeMethods.RDW_ALLCHILDREN | NativeMethods.RDW_UPDATENOW);
            }
            m_VncRedrawOff = false;
        }

        private void MoveWindow(string src, int x, int y)
        {
            if (!SuperPuTTY.IsLayoutChanging)
            {
                bool success = NativeMethods.MoveWindow(m_AppWin, x, y, this.Width, this.Height, this.Visible);
                m_LastMoveSize = new System.Drawing.Size(this.Width, this.Height);
                if (Log.IsInfoEnabled)
                {
                    Log.InfoFormat("MoveWindow [{3,-15}{4,20}] w={0,4}, h={1,4}, visible={2}, success={5}, hnd={6}", this.Width, this.Height, this.Visible, src, this.Name, success, m_AppWin);
                }
            }
        }

        public bool ReFocusPuTTY(string caller)
        {
            if (m_Embedded)
            {
                // Same window, same thread: plain keyboard focus, nothing to bring to front.
                // Focus goes through this panel so WinForms tracks it as the active control
                // (and restores it on Alt+Tab back); OnGotFocus hands it to the terminal.
                if (this.ExternalProcessCaptured && NativeMethods.GetFocus() != this.m_AppWin)
                {
                    this.Focus();
                }
                return this.ExternalProcessCaptured;
            }

            bool result = false;
            if (proto == Data.ConnectionProtocol.VNC)
            {
                // VNC is placed by StabilizeAndShowVnc; only re-place it here if the size changed
                if (m_LastMoveSize != this.Size)
                {
                    this.MoveWindow("RestoreTabSwitch");
                }
            }
            else if (proto == Data.ConnectionProtocol.RDP)
            {/* If we don't move the window on tab refocus, the contents will be offset depending on screen DPI */
                this.MoveWindow("RestoreTabSwitch");
            }
            if (this.ExternalProcessCaptured && NativeMethods.GetForegroundWindow() != this.m_AppWin)
            {
                settingForeground = true;
                result = NativeMethods.SetForegroundWindow(this.m_AppWin);
                if (result)
                    NativeMethods.InvalidateRect(this.m_AppWin, IntPtr.Zero, false);
                Log.InfoFormat("[{0}] ReFocusPuTTY - puttyTab={1}, caller={2}, result={3}", this.m_AppWin, this.Parent.Text, caller, result);
            }

            return result;
        }

        /// <summary>
        /// Wait for child process tree to reach final window state.
        /// Process can spawn children and end itself, so try to track it if needed
        ///  and return new process if needed
        /// </summary>
        /// <param name="prc">The first child process to start tracing on</param>
        private Process WaitForTargetProcess(Process prc)
        {
            // Wait for application to start and become idle
            if (proto != SuperPutty.Data.ConnectionProtocol.WINCMD &&
                proto != SuperPutty.Data.ConnectionProtocol.PS &&
                proto != SuperPutty.Data.ConnectionProtocol.WSL) /* Console applications don't respond to some GUI specific calls */
                prc.WaitForInputIdle();

            return prc;
        }

        private void AttachToWindow()
        {
            if (this.m_AppWin != IntPtr.Zero)
            {
                // Set the application as a child of the parent form
                NativeMethods.SetParent(m_AppWin, this.Handle);

                // Show it! (must be done before we set the windows visibility parameters below
                NativeMethods.ShowWindow(m_AppWin, NativeMethods.WindowShowStyle.Maximize);

                // set window parameters (how it's displayed)
                long lStyle = NativeMethods.GetWindowLong(m_AppWin, NativeMethods.GWL_STYLE);
                lStyle &= ~NativeMethods.WS_BORDER;
                if (this.proto == SuperPutty.Data.ConnectionProtocol.VNC)
                    lStyle |= NativeMethods.WS_HSCROLL | NativeMethods.WS_VSCROLL;
                NativeMethods.SetWindowLong(m_AppWin, NativeMethods.GWL_STYLE, lStyle);

                // no focus hooks for an embedded terminal: it has no process to watch and its
                // window is already in ours, so the window events below would only misfire
                if (!this.m_Embedded)
                {
                    NativeMethods.WinEventDelegate lpfnWinEventProc = new NativeMethods.WinEventDelegate(WinEventProc);
                    this.lpfnWinEventProcs.Add(lpfnWinEventProc);
                    uint eventType = (uint)NativeMethods.WinEvents.EVENT_OBJECT_NAMECHANGE;
                    this.m_hWinEventHooks.Add(NativeMethods.SetWinEventHook(eventType, eventType, IntPtr.Zero, lpfnWinEventProc, (uint)m_Process.Id, 0, NativeMethods.WINEVENT_OUTOFCONTEXT));
                    if ((lStyle & NativeMethods.WS_DLGFRAME) == 0)
                    {
                        eventType = (uint)NativeMethods.WinEvents.EVENT_SYSTEM_FOREGROUND;
                        this.m_hWinEventHooks.Add(NativeMethods.SetWinEventHook(eventType, eventType, IntPtr.Zero, lpfnWinEventProc, (uint)m_Process.Id, 0, NativeMethods.WINEVENT_OUTOFCONTEXT));
                    }
                }
            }
            else
            {
                Messenger.MessageBox("Process window not found!", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                try {
                    m_Process.Kill();
                } 
                catch (InvalidOperationException ex)
                {
                    Log.WarnFormat("no process window found to kill: {0}", ex.Message);
                }
                return;
            }
        }

        private int GetMaxWindowPoolingTime()
        {
            return this.proto == SuperPutty.Data.ConnectionProtocol.RDP ? 30 : 10;
        }

        private bool IsWindowAppliesForInherit(IntPtr hWnd)
        {
            switch (this.proto)
            {
                case SuperPutty.Data.ConnectionProtocol.RDP:
                    StringBuilder winTitleBuf = new StringBuilder(256);
                    int winTitleLen = NativeMethods.GetWindowText(hWnd, winTitleBuf, winTitleBuf.Capacity - 1);
                    Log.Info("IsWindowAppliesForInherit: Evaluating window " + winTitleBuf.ToString());
                    if (winTitleLen > 0 && (winTitleBuf.ToString().Contains(" - Remote Desktop Connection") || winTitleBuf.ToString().Contains("FreeRDP: ")))
                        return true;
                    return false;
                default:
                    return true;
            }
        }

        private void CreateVirtWindow()
        {
            Log.Info("Creating virtual window");
            IntPtr hWnd = NativeMethods.CreateWindowEx(NativeMethods.WS_EX_TRANSPARENT ,new StringBuilder("STATIC"), new StringBuilder(""), 0, 1, 1,
                        1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            m_AppWin = hWnd;
            if (hWnd == IntPtr.Zero)
                Log.Info("Failed to create virtual window");
        }

        private void bgWinTracker_DoWork(object sender, DoWorkEventArgs e)
        {
            while (true)
            {
                System.Threading.Thread.Sleep(1000);
                m_Process.Refresh();
                if (this.IsWindowAppliesForInherit(m_Process.MainWindowHandle))
                {
                    e.Result = m_Process.MainWindowHandle;
                    break;
                }
            }
        }

        private void bgWinTracker_Done(
            object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Error != null || e.Cancelled)
                return;

            m_AppWin = (IntPtr)e.Result;
            Log.Info("Catched delayed window from caller bgWinTracker_Done");
            b_AppWinFinal = true;

            this.AttachToWindow();
            // Move the child so it's located over the parent
            this.MoveWindow("OnVisChanged");
            
            if (RefocusOnVisChanged && NativeMethods.GetForegroundWindow() != this.m_AppWin)
            {
                this.BeginInvoke(new MethodInvoker(delegate { this.ReFocusPuTTY("OnVisChanged"); }));
            }
        }

        #region Focus Change Handling
        /*************************** Begin Hack to watch for windows focus change events **************************************
        * This is based on this form post:
        * http://social.msdn.microsoft.com/Forums/en-US/clr/thread/c04e343f-f2e7-469a-8a54-48ca84f78c28
        *
        * The idea is to watch for the EVENT_SYSTEM_FOREGROUND window, and when we see that from the putty terminal window
        * bring the superputty window to the foreground
         * 
         * Other hacks:
         * http://stackoverflow.com/questions/4867210/how-to-bring-a-window-foreground-using-c
         * http://stackoverflow.com/questions/46030/c-sharp-force-form-focus
        */

        bool settingForeground = false;
        bool isSwitchingViaAltTab = false;

        void OnSystemSwitch(object sender, GlobalWindowEventArgs e)
        {
            switch (e.eventType)
            {
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_SWITCHSTART:
                    this.isSwitchingViaAltTab = true;
                    break;
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_SWITCHEND:
                    this.isSwitchingViaAltTab = false;
                    break;
            }
        }

        void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (m_AppWin != hwnd)
                return;

            switch (eventType)
            {
                case (uint)NativeMethods.WinEvents.EVENT_OBJECT_NAMECHANGE:
                    UpdateTitle();
                    break;
                case (uint)NativeMethods.WinEvents.EVENT_SYSTEM_FOREGROUND:
                    UpdateForeground();
                    break;
            }
        }

        void UpdateForeground()
        {
            // if we got the EVENT_SYSTEM_FOREGROUND, and the hwnd is the putty terminal hwnd (m_AppWin)
            // then bring the supperputty window to the foreground
            Log.DebugFormat("[{0}] HandlingForegroundEvent: settingFG={1}", m_AppWin, settingForeground);
            if (settingForeground)
            {
                settingForeground = false;
                return;
            }


            // This is the easiest way I found to get the superputty window to be brought to the top
            // if you leave TopMost = true; then the window will always be on top.
            if (this.TopLevelControl != null)
            {
                Form form = SuperPuTTY.MainForm;
                if (form.WindowState == FormWindowState.Minimized)
                {
                    return;
                }

                DesktopWindow window = DesktopWindow.GetFirstDesktopWindow();
                this.m_windowActivator.ActivateForm(form, window, m_AppWin);

                // focus back to putty via setting active dock panel
                ctlPuttyPanel parent = (ctlPuttyPanel)this.Parent;
                if (parent != null && parent.DockPanel != null)
                {
                    if (parent.DockPanel.ActiveDocument != parent && parent.DockState == DockState.Document)
                    {
                        string activeDoc = parent.DockPanel.ActiveDocument != null
                            ? ((ToolWindow)parent.DockPanel.ActiveDocument).Text : "?";
                        Log.InfoFormat("[{0}] Setting Active Document: {1} -> {2}", m_AppWin, activeDoc, parent.Text);
                        parent.Show();
                    }
                    else
                    {
                        // give focus back
                        this.ReFocusPuTTY("WinEventProc-FG, AltTab=" + isSwitchingViaAltTab);
                    }
                }
            }
        }

        private void UpdateTitle()
        {
            if (this.m_AppWin == IntPtr.Zero)
            {
                // no window to ask: the session has not started yet, or it is already closed
                return;
            }
            int length = (int)NativeMethods.SendMessage(m_AppWin, NativeMethods.WM_GETTEXTLENGTH, 0, 0) + 1;
            StringBuilder sb = new StringBuilder(length + 1);
            NativeMethods.SendMessage(m_AppWin, NativeMethods.WM_GETTEXT, sb.Capacity, sb);
            this.SetTabText(sb.ToString());
        }

        /// <summary>
        /// Put a terminal title on the tab, following the TabTextBehavior setting.
        /// </summary>
        /// <param name="controlText">Title of the terminal window</param>
        private void SetTabText(string controlText)
        {
            ctlPuttyPanel parent = this.Parent as ctlPuttyPanel;
            if (parent == null || this.IsDisposed)
            {
                // tab is gone, nothing to rename
                return;
            }
            string parentText = parent.TextOverride;

            switch ((SuperPutty.frmSuperPutty.TabTextBehavior)Enum.Parse(typeof(frmSuperPutty.TabTextBehavior), SuperPuTTY.Settings.TabTextBehavior))
            {
                case frmSuperPutty.TabTextBehavior.Static:
                    parent.Text = parentText;
                    break;
                case frmSuperPutty.TabTextBehavior.Dynamic:
                    parent.Text = controlText;
                    break;
                case frmSuperPutty.TabTextBehavior.Mixed:
                    parent.Text = parentText + ": " + controlText;
                    break;
            }
        }

        /// <summary>
        /// Title callback from the embedded PuTTY (wintw_set_title in the DLL). It runs on this
        /// thread, but the first one comes while putty_session_create() is still running, so
        /// m_AppWin is not set yet, and one can also arrive after the terminal window was
        /// destroyed. Read the title from the argument, never from the window, and drop the
        /// callbacks that come after the session closed.
        /// </summary>
        /// <param name="ctx">Not used</param>
        /// <param name="title">New terminal title</param>
        void OnEmbeddedTitle(IntPtr ctx, string title)
        {
            if (this.m_SessionClosed)
            {
                return;
            }
            this.SetTabText(title ?? "");
        }

        public event EventHandler InnerApplicationFocused;

        void OnInnerApplicationFocused()
        {
            if (this.InnerApplicationFocused != null)
            {
                this.InnerApplicationFocused(this, EventArgs.Empty);
            }
        }

        /*************************** End Hack to watch for windows focus change events ***************************************/
        #endregion

        /// <summary>
        /// Start the session in the embedded PuTTY as a child window of this panel.
        /// No process, no window capture, no focus hooks: it is one window with SuperXPuTTY.
        /// </summary>
        private void CreateEmbeddedSession()
        {
            this.m_Embedded = true;
            // focusable, so WinForms can make it the active control (see OnGotFocus)
            this.SetStyle(ControlStyles.Selectable, true);
            this.m_OnTitle = this.OnEmbeddedTitle;
            this.m_OnClosed = (ctx, exitCode) =>
            {
                // The terminal window is gone (session ended, or we destroyed it)
                this.m_AppWin = IntPtr.Zero;
                this.m_SessionClosed = true;
                if (!this.m_Closing && this.IsHandleCreated && !this.IsDisposed)
                {
                    // PuTTY is mid-teardown here: close the tab afterwards
                    try
                    {
                        this.BeginInvoke(new MethodInvoker(() =>
                        {
                            // check again, the tab may have been closed while this was queued
                            if (!this.m_Closing && !this.IsDisposed)
                            {
                                this.m_CloseCallback?.Invoke(exitCode != 0);
                            }
                        }));
                    }
                    // BeginInvoke itself can fail if the handle goes away between the check and the call
                    catch (InvalidOperationException) { }
                }
            };

            // keep them alive for the DLL from here on, whatever happens to this panel
            m_EmbeddedCallbacks.Add(this.m_OnTitle);
            m_EmbeddedCallbacks.Add(this.m_OnClosed);

            try
            {
                this.m_AppWin = PuttyEmbed.CreateSession(this.Handle, this.ApplicationParameters, this.m_OnTitle, this.m_OnClosed);
                Log.InfoFormat("Embedded PuTTY session started, hwnd={0}", this.m_AppWin);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // the second pair is what the runtime throws when the dll is on disk but cannot
                // actually be used; PuttyEmbed.IsAvailable filters most of that out, this is the
                // rest of it
                Log.WarnFormat("Could not start embedded PuTTY session: {0}", ex.Message);
                Messenger.MessageBox("Could not start PuTTY session: " + ex.Message, "PuTTY command line error", MessageBoxButtons.OK, MessageBoxIcon.Error);

                // Nothing to show: close the tab, like the old code did when the PuTTY process
                // it started exited right away. Queued, because we are still inside the code
                // opening this tab - closing it here would re-enter Show().
                this.m_SessionClosed = true;
                if (this.IsHandleCreated && !this.IsDisposed)
                {
                    this.BeginInvoke(new MethodInvoker(() =>
                    {
                        if (!this.m_Closing && !this.IsDisposed)
                        {
                            this.m_CloseCallback?.Invoke(true);
                        }
                    }));
                }
            }
        }

        /// <summary>
        /// Keys typed into an embedded terminal go to PuTTY untouched, as they did when it was a
        /// separate window: no WinForms shortcuts, menu mnemonics or Tab/arrow navigation.
        /// SuperXPuTTY's own shortcuts come from the low-level keyboard hook in frmSuperPutty.
        /// The message is delivered here and reported as handled, because PuTTY translates
        /// keys itself: the TranslateMessage of the WinForms loop would type every key twice.
        /// </summary>
        /// <summary>Focus given to this panel (tab switch, Alt+Tab back, click) belongs to the terminal</summary>
        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            if (this.m_Embedded && this.m_AppWin != IntPtr.Zero)
            {
                NativeMethods.SetFocus(this.m_AppWin);
            }
        }

        public override bool PreProcessMessage(ref Message msg)
        {
            if (this.m_Embedded && msg.HWnd == this.m_AppWin && this.m_AppWin != IntPtr.Zero)
            {
                NativeMethods.SendMessage(msg.HWnd, (uint)msg.Msg, msg.WParam, msg.LParam);
                return true;
            }
            return base.PreProcessMessage(ref msg);
        }

        #region Base Overrides
       
        /// <summary>
        /// Force redraw of control when size changes
        /// </summary>
        /// <param name="e">Not used</param>
        protected override void OnSizeChanged(EventArgs e)
        {
            this.Invalidate();
            base.OnSizeChanged(e);
        }
       
        /// <summary>
        /// Create (start) the hosted application when the parent becomes visible
        /// </summary>
        /// <param name="e">Not used</param>
        protected override void OnVisibleChanged(EventArgs e)
        {           
            if (!m_Created && !String.IsNullOrEmpty(ApplicationName)) // only allow one instance of the child
            {
                m_Created = true;
                m_AppWin = IntPtr.Zero;
                if (PuttyEmbed.SupportsEmbedded(this.proto))
                {
                    this.CreateEmbeddedSession();
                }
                else
                {
                    try
                    {
                        if (!File.Exists(ApplicationName))
                        {
                            Messenger.MessageBox(ApplicationName + " not found in configured path, please go to Tools->Settings and set the correct path", "Application Not Found", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            return;
                        }
                        m_Process = new Process
                        {
                            EnableRaisingEvents = true,
                            StartInfo =
                            {
                                FileName = ApplicationName,
                                Arguments = ApplicationParameters,
                                WindowStyle = ProcessWindowStyle.Maximized
                            }
                        };

                        if (!string.IsNullOrEmpty(this.ApplicationWorkingDirectory) &&
                            Directory.Exists(this.ApplicationWorkingDirectory))
                        {
                            m_Process.StartInfo.WorkingDirectory = this.ApplicationWorkingDirectory;
                        }

                        m_Process.Exited += delegate {
                            m_CloseCallback?.Invoke(true);
                        };

                        m_Process.Start();

                        m_Process = this.WaitForTargetProcess(m_Process);
                        if (this.IsWindowAppliesForInherit(m_Process.MainWindowHandle))
                        {
                            m_AppWin = m_Process.MainWindowHandle;

                            if (IntPtr.Zero == m_AppWin)
                            {
                                int poolInterval = this.GetMaxWindowPoolingTime();
                                Log.WarnFormat("Unable to get handle for process on first try.{0}", LoopWaitForHandle ? "  Polling " + poolInterval + " s for handle." : "");
                                if (LoopWaitForHandle)
                                {
                                    DateTime startTime = DateTime.Now;
                                    while ((DateTime.Now - startTime).TotalSeconds < poolInterval)
                                    {
                                        System.Threading.Thread.Sleep(50);

                                        // Refresh Process object's view of real process
                                        m_Process.Refresh();
                                        if (!this.IsWindowAppliesForInherit(m_Process.MainWindowHandle))
                                            continue;
                                        m_AppWin = m_Process.MainWindowHandle;
                                        if (IntPtr.Zero != m_AppWin)
                                        {
                                            Log.Info("Successfully found handle via polling " + (DateTime.Now - startTime).TotalMilliseconds + " ms");
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            b_AppWinFinal = false;
                            this.CreateVirtWindow();
                            bgWinTracker.DoWork += new DoWorkEventHandler(bgWinTracker_DoWork);
                            bgWinTracker.RunWorkerCompleted += new RunWorkerCompletedEventHandler(bgWinTracker_Done);
                            bgWinTracker.RunWorkerAsync();
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        /* Possible Causes:
                         * No file name was specified in the Process component's StartInfo.
                         * -or-
                         * The ProcessStartInfo.UseShellExecute member of the StartInfo property is true while ProcessStartInfo.RedirectStandardInput, 
                         * ProcessStartInfo.RedirectStandardOutput, or ProcessStartInfo.RedirectStandardError is true. 
                         */
                        Messenger.MessageBox(ex.Message, "Invalid Operation Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        throw;
                    }
                    catch (Win32Exception ex)
                    {
                        /*
                         * Checks are elsewhere to ensure these don't occur, but incase they do we're gonna bail with a nasty exception
                         * which will hopefully send users kicking and screaming at me to fix this (And hopefully they will include a 
                         * stacktrace!)
                         */
                        if (ex.NativeErrorCode == NativeMethods.ERROR_ACCESS_DENIED)
                        {
                            throw;
                        }
                        else if (ex.NativeErrorCode == NativeMethods.ERROR_FILE_NOT_FOUND)
                        {
                            throw;
                        }
                    }

                    if (SuperPuTTY.PuTTYAppName + " Command Line Error" == this.m_Process.MainWindowTitle)
                    {
                        // dont' try to capture or manipulate the window
                        Log.WarnFormat("Error while creating putty session: title={0}, handle={1}.  Abort capture window", this.m_Process.MainWindowTitle, this.m_AppWin);
                        Messenger.MessageBox("Could not start putty session: Arguments passed to commandline are invalid.", "PuTTY command line error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        this.m_AppWin = IntPtr.Zero;
                    }
                
                    this.AttachToWindow();
                }
            }

            if (!this.Visible && m_VncRedrawOff)
            {
                m_VncSettleTimer?.Stop();
                this.EndVncStabilize(false);
            }
            if (this.proto == Data.ConnectionProtocol.VNC && !m_Embedded && this.Visible
                && this.m_Created && this.b_AppWinFinal && this.ExternalProcessCaptured)
            {
                this.StabilizeAndShowVnc("OnVisChanged");
            }
            else if (this.Visible && this.m_Created && this.b_AppWinFinal && this.ExternalProcessCaptured)
            {
                // Move the child so it's located over the parent
                this.MoveWindow("OnVisChanged");
                if (this.m_DisplayChangePending)
                {
                    this.RefreshAfterDisplayChange();
                }

                if (RefocusOnVisChanged && NativeMethods.GetForegroundWindow() != this.m_AppWin)
                {
                    this.BeginInvoke(new MethodInvoker(delegate { this.ReFocusPuTTY("OnVisChanged"); }));
                }
            }

            base.OnVisibleChanged(e);
        }

        
        /// <summary>
        /// Send a close message to the hosted application window when the parent is destroyed
        /// </summary>
        /// <param name="e"></param>
        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (this.m_Embedded)
            {
                // Our own child: destroying it ends the session. Don't report that back as
                // PuTTY closing the tab, the tab is already closing.
                this.m_Closing = true;
                if (this.m_AppWin != IntPtr.Zero)
                {
                    NativeMethods.DestroyWindow(this.m_AppWin);
                    this.m_AppWin = IntPtr.Zero;
                }
                base.OnHandleDestroyed(e);
                return;
            }

            if (this.ExternalProcessCaptured)
            {
                // Send WM_DESTROY instead of WM_CLOSE, so that the Client doesn't
                // ask in the Background whether the session shall be closed.
                // Otherwise an annoying beep is generated everytime a terminal session is closed.
                if (this.ApplicationCloseWithDestroy) {
                    NativeMethods.PostMessage(m_AppWin, NativeMethods.WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
                } else {
                    NativeMethods.PostMessage(m_AppWin, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }

                System.Threading.Thread.Sleep(ClosePuttyWaitTimeMs);

                m_AppWin = IntPtr.Zero;
                if (this.bgWinTracker.IsBusy == true)
                    this.bgWinTracker.CancelAsync();
            }

            base.OnHandleDestroyed(e);
        }

        /// <summary>
        /// Refresh the hosted applications window when the parent changes size
        /// </summary>
        /// <param name="e"></param>
        protected override void OnResize(EventArgs e)
        {
            // if valid
            if (ExternalProcessCaptured)
            {
                // if not minimizing && visible
                if (this.Height > 0 && this.Width > 0 && this.Visible)
                {
                    this.MoveWindow("OnResize");
                }
            }
            base.OnResize(e);
        }

        public bool ExternalProcessCaptured { get { return this.m_AppWin != IntPtr.Zero; } }

        #endregion    
    
    }

}
