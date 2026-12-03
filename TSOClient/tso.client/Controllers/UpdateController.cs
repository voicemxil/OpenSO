using FSO.Client.UI.Controls;
using FSO.Client.UI.Framework;
using FSO.Client.UI.Panels;
using FSO.Common;
using FSO.Common.Utils;
using FSO.Server.Clients;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FSO.Client.Controllers
{
    public class UpdateController : IDisposable
    {
        private UIAlert _UpdaterAlert;
        public ApiClient Api;
        private Action<bool> Continue;
        // Target version_name requested by the server, kept so the update notice can name it.
        private string _PendingUpdateVersion = "";

        // --- OpenSO Launcher hand-off (see Documentation/Updates.md) ---------------------------------------
        // A Launcher-managed install carries a marker file in the game install root that names the launcher
        // executable. On a version mismatch the game hands the update back to the launcher via
        // "<launcher> --update-game" and exits. Installs the launcher does not manage have no marker and are
        // told to update through the launcher; nothing is ever patched from inside the game.

        /// <summary>
        /// Marker file the OpenSO Launcher writes into the game install root. Resolved relative to the working
        /// directory, which is the game install root.
        /// UTF-8, single line, absolute path to the launcher executable.
        /// </summary>
        private const string LauncherMarkerFile = "openso-launcher.path";

        /// <summary>Argument that tells the launcher to update this game install and relaunch it.</summary>
        private const string LauncherUpdateArgument = "--update-game";

        public UpdateController(Action<bool> continueFunc)
        {
            Api = new ApiClient(ApiClient.CDNUrl ?? GlobalSettings.Default.GameEntryUrl);
            Continue = continueFunc;
        }

        public void Dispose()
        {

        }

        public void RejectUpdate()
        {
            GameThread.NextUpdate(state =>
            {
                UIScreen.RemoveDialog(_UpdaterAlert);
                if (state.ShiftDown)
                {
                    _UpdaterAlert = UIScreen.GlobalShowAlert(new UIAlertOptions
                    {
                        Title = GameFacade.Strings.GetString("f101", "11"),
                        Message = GameFacade.Strings.GetString("f101", "12"),
                        Width = 500,
                        Buttons = UIAlertButton.Ok(y =>
                        {
                            //Regulator.AsyncTransition("AvatarData");
                            UIScreen.RemoveDialog(_UpdaterAlert);
                            Continue(true);
                            //View.LoginDialog.Visible = true;
                            //View.LoginProgress.Visible = true;
                        })
                    }, true);
                }
                else
                {
                    Continue(false);
                    //View.LoginDialog.Visible = true;
                    //View.LoginProgress.Visible = true;
                    //Regulator.AsyncReset();
                }
            });
        }

        /// <summary>
        /// The server requires a different client version. Updates are installed by the OpenSO Launcher on
        /// every platform: it verifies each download's hash, applies it transactionally and can roll back.
        /// The old in-game patcher (download into PatchFiles/, then run update.exe) did none of that and is
        /// no longer shipped, so a mismatch is never patched from inside the game. <paramref name="url"/>
        /// (the server's legacy full-zip location) is deliberately unused.
        /// </summary>
        public void DoUpdate(string versionName, string url)
        {
            _PendingUpdateVersion = versionName;
            ShowLauncherUpdateRequired();
        }

        /// <summary>
        /// Returns the launcher executable path if this install is Launcher-managed, otherwise null. Managed
        /// iff the marker file exists AND the path it names exists on disk. Never throws - a missing,
        /// unreadable, empty or whitespace-only marker, or a path that no longer exists, all read as "not
        /// managed" so callers show the "update through the launcher" notice instead.
        /// </summary>
        private static string GetLauncherPath()
        {
            try
            {
                if (!System.IO.File.Exists(LauncherMarkerFile)) return null;
                var launcherPath = System.IO.File.ReadAllText(LauncherMarkerFile).Trim();
                if (string.IsNullOrWhiteSpace(launcherPath)) return null;
                // "exists on disk" per the hand-off contract - a plain executable on Windows/Linux, or
                // possibly an .app bundle (a directory) on macOS.
                if (!System.IO.File.Exists(launcherPath) && !System.IO.Directory.Exists(launcherPath)) return null;
                return launcherPath;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Hands the update back to the OpenSO Launcher: starts "&lt;launcher&gt; --update-game" (working dir =
        /// the launcher's own folder) and shuts the game down, so the
        /// Launcher can update the game and relaunch it. Returns true if the launcher was started (the game is
        /// now being killed); false if it could not be started, so the caller can return the player to login.
        /// </summary>
        private bool TryHandoffToLauncher(string launcherPath)
        {
            try
            {
                var startInfo = new ProcessStartInfo(launcherPath, LauncherUpdateArgument)
                {
                    WorkingDirectory = System.IO.Path.GetDirectoryName(launcherPath) ?? ""
                };
                System.Diagnostics.Process.Start(startInfo);
            }
            catch (Exception)
            {
                return false;
            }

            // Started cleanly - exit the game so the launcher can replace its files.
            UIScreen.RemoveDialog(_UpdaterAlert);
            GameFacade.Kill();
            return true;
        }

        /// <summary>
        /// Version-mismatch notice, all platforms. Launcher-managed installs get a Yes/No (Yes = hand off
        /// to the launcher, which updates the game and relaunches it; No = RejectUpdate, so the hold-Shift
        /// version-gate bypass keeps working). Installs the launcher does not manage get an informational
        /// OK pointing at the launcher, which also routes through RejectUpdate for the same Shift bypass.
        /// </summary>
        private void ShowLauncherUpdateRequired()
        {
            var launcherPath = GetLauncherPath();
            var launcherManaged = launcherPath != null;

            var options = new UIAlertOptions
            {
                Title = GameFacade.Strings.GetString("f101", "21"),
                Message = GameFacade.Strings.GetString("f101", launcherManaged ? "33" : "32", new string[] { _PendingUpdateVersion, GlobalSettings.Default.ClientVersion }),
                Width = 500
            };
            if (launcherManaged)
            {
                options.Buttons = UIAlertButton.YesNo(x =>
                {
                    if (TryHandoffToLauncher(launcherPath)) return;
                    UIScreen.RemoveDialog(_UpdaterAlert);
                    Continue(false);
                },
                x =>
                {
                    RejectUpdate();
                });
            }
            else
            {
                options.Buttons = UIAlertButton.Ok(y =>
                {
                    RejectUpdate();
                });
            }
            _UpdaterAlert = UIScreen.GlobalShowAlert(options, true);
        }
    }
}
