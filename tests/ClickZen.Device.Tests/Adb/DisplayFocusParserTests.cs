using AdvancedSharpAdbClient.Models;
using ClickZen.Core.Geometry;
using ClickZen.Device.Adb;
using ClickZen.Device.Adb.Parsing;

namespace ClickZen.Device.Tests.Adb;

public sealed class DisplayFocusParserTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Exact verbatim output reported in GitHub Issue #4 (MuMu 12 v6.4.6.0, 127.0.0.1:16416).</summary>
    private const string Issue4FilteredOutput = """
        mCurrentFocus=null
        mFocusedApp=null
        mCurrentFocus=null
        mFocusedApp=ActivityRecord{24e8c12 u0 app.lawnchair/.LawnchairLauncher t2}
        mCurrentFocus=Window{404da34 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity}
        mFocusedApp=ActivityRecord{1f470d5 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity t518}
        """;

    private const string FullMuMuMultiDisplayDumpsys = """
        WINDOW MANAGER LAST ANR (dumpsys window lastanr)
          Display: mDisplayId=0
            init=1600x900 240dpi cur=1600x900
            mCurrentFocus=Window{deadbeef u0 com.stale.crashed/.CrashActivity}
            mFocusedApp=ActivityRecord{deadbeef u0 com.stale.crashed/.CrashActivity t11}

        WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
          Display: mDisplayId=1 (organized)
            init=1600x900 240dpi cur=1600x900 app=1600x900
            mCurrentFocus=null
            mFocusedApp=null
          Display: mDisplayId=0 (organized)
            init=1600x900 240dpi cur=1600x900 app=1600x900
            mCurrentFocus=null
            mFocusedApp=ActivityRecord{24e8c12 u0 app.lawnchair/.LawnchairLauncher t2}
          Display: mDisplayId=2 (organized)
            init=900x1600 320dpi cur=761x1376 app=761x1376
            mCurrentFocus=Window{404da34 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity}
            mFocusedApp=ActivityRecord{1f470d5 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity t518}

        WINDOW MANAGER WINDOWS (dumpsys window windows)
          mGlobalConfiguration={1.0 ?mcc?mnc}
          mTopFocusedDisplayId=2
        """;

    [Fact]
    public void Issue4_filtered_dumpsys_resolves_foreground_game_over_launcher()
    {
        var active = DisplayFocusParser.Parse(Issue4FilteredOutput);

        Assert.Equal("com.lilithgame.pgame.android.cn", active.ForegroundPackage);
        Assert.Equal("com.farlightgames.igame.SplashActivity", active.ForegroundActivity);
        Assert.Equal("com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity", active.ForegroundComponent);
        Assert.Equal(3, active.Displays.Count);
    }

    [Fact]
    public void Full_mumu_multidisplay_dumpsys_skips_last_anr_and_selects_virtual_display()
    {
        var active = DisplayFocusParser.Parse(FullMuMuMultiDisplayDumpsys);

        Assert.Equal(2, active.DisplayId);
        Assert.Equal(new SizeI(761, 1376), active.Size);
        Assert.Equal(320, active.Density);
        Assert.Equal("com.lilithgame.pgame.android.cn", active.ForegroundPackage);
        Assert.Equal("com.farlightgames.igame.SplashActivity", active.ForegroundActivity);
    }

    [Fact]
    public void Virtual_display_with_game_wins_even_when_top_focus_briefly_points_to_display0_launcher()
    {
        var unfocusedHost = FullMuMuMultiDisplayDumpsys.Replace("mTopFocusedDisplayId=2", "mTopFocusedDisplayId=0", StringComparison.Ordinal);

        var active = DisplayFocusParser.Parse(unfocusedHost);

        Assert.Equal(2, active.DisplayId);
        Assert.Equal("com.lilithgame.pgame.android.cn", active.ForegroundPackage);
    }

    [Fact]
    public void Preferred_display_id_from_mumu_ipc_selects_active_tab_between_two_kept_alive_games()
    {
        const string twoGames = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=0 (organized)
                init=1600x900 240dpi cur=1600x900
                mCurrentFocus=null
                mFocusedApp=ActivityRecord{111 u0 app.lawnchair/.LawnchairLauncher t2}
              Display: mDisplayId=2 (organized)
                init=1920x1080 320dpi cur=1920x1080
                mCurrentFocus=Window{222 u0 com.hypergryph.arknights/com.u8.sdk.U8UnityContext}
                mFocusedApp=ActivityRecord{223 u0 com.hypergryph.arknights/com.u8.sdk.U8UnityContext t10}
              Display: mDisplayId=4 (organized)
                init=900x1600 320dpi cur=900x1600
                mCurrentFocus=Window{404da34 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity}
                mFocusedApp=ActivityRecord{1f470d5 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity t518}
            WINDOW MANAGER WINDOWS (dumpsys window windows)
              mTopFocusedDisplayId=2
            """;

        var tab4 = DisplayFocusParser.Parse(twoGames, preferredDisplayId: 4);
        Assert.Equal(4, tab4.DisplayId);
        Assert.Equal("com.lilithgame.pgame.android.cn", tab4.ForegroundPackage);
        Assert.Equal(new SizeI(900, 1600), tab4.Size);

        var tab2 = DisplayFocusParser.Parse(twoGames, preferredDisplayId: 2);
        Assert.Equal(2, tab2.DisplayId);
        Assert.Equal("com.hypergryph.arknights", tab2.ForegroundPackage);
    }

    [Fact]
    public void System_window_in_current_focus_falls_back_to_focused_app_on_same_display()
    {
        const string notificationShade = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=0
                init=1080x2400 420dpi cur=1080x2400
                mCurrentFocus=Window{9f812 u0 NotificationShade}
                mFocusedApp=ActivityRecord{abc12 u0 com.android.settings/.Settings t9}
            """;

        var active = DisplayFocusParser.Parse(notificationShade);
        Assert.Equal(0, active.DisplayId);
        Assert.Equal("com.android.settings", active.ForegroundPackage);
        Assert.Equal(".Settings", active.ForegroundActivity);
    }

    [Fact]
    public async Task AdbService_GetActiveDisplayAsync_parses_dumpsys_window()
    {
        var (client, fake) = FakeAdbClient.Create();
        using var svc = new AdbService(client, null, null, new ManualTimeProvider());
        fake.Devices.Add(new DeviceData { Serial = "127.0.0.1:16416", State = DeviceState.Online });
        fake.Shell = (_, cmd, _) => Task.FromResult<IEnumerable<string>>(
            cmd == "dumpsys window"
                ? FullMuMuMultiDisplayDumpsys.Replace("\r", "", StringComparison.Ordinal).Split('\n')
                : []);

        var active = await svc.GetActiveDisplayAsync("127.0.0.1:16416", preferredDisplayId: null, Ct);

        Assert.Equal(2, active.DisplayId);
        Assert.Equal("com.lilithgame.pgame.android.cn", active.ForegroundPackage);
        Assert.Equal(new SizeI(761, 1376), active.Size);
    }

    // Verbatim focus/header layout from Issue #9 Device A (Xiaomi 24018RPACC, Android 16 / HyperOS 3),
    // with standard init/cur geometry lines for each display block.
    private const string Issue9HyperOsDeviceA = """
        WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
          Display: mDisplayId=96
            init=1080x720 1dpi cur=1080x720
            mCurrentFocus=null
            mFocusedApp=null
            mInputMethodWindow=null  Display: mDisplayId=0 (organized)
            init=2032x3048 400dpi cur=2032x3048
            mCurrentFocus=Window{5f8f5ab u0 NotificationShade}
            mFocusedApp=ActivityRecord{59830491 u0 com.android.settings/.MainSettings t4159}
        WINDOW MANAGER WINDOWS (dumpsys window windows)
          mTopFocusedDisplayId=0
        """;

    // Verbatim focus/header layout from Issue #9 Device B (Xiaomi 25098PN5AC, Android 17 / HyperOS 4,
    // back display 1 + scrcpy virtual display 231).
    private const string Issue9HyperOsDeviceB = """
        WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
          Display: mDisplayId=231
            init=904x572 1dpi cur=904x572
            mCurrentFocus=null
            mFocusedApp=null
            mImeWindow=null  Display: mDisplayId=1 (organized)
            init=904x572 320dpi cur=904x572
            mImeWindow=null
            mCurrentFocus=null
            mFocusedApp=ActivityRecord{59356904 u0 com.xiaomi.subscreencenter/.SubScreenLauncher t4}
            mImeWindow=null  Display: mDisplayId=0 (organized)
            init=1220x2656 520dpi cur=1220x2656
            mCurrentFocus=Window{646a490 u0 NotificationShade}
            mFocusedApp=ActivityRecord{99693139 u0 com.android.settings/.MainSettings t24521}
        WINDOW MANAGER WINDOWS (dumpsys window windows)
          mTopFocusedDisplayId=0
        """;

    [Fact]
    public void Issue9_hyperos3_concatenated_display_header_keeps_focus_and_geometry_on_display0()
    {
        var active = DisplayFocusParser.Parse(Issue9HyperOsDeviceA);

        Assert.Equal(0, active.DisplayId);
        Assert.Equal(new SizeI(2032, 3048), active.Size);
        Assert.Equal(400, active.Density);
        Assert.Equal("com.android.settings", active.ForegroundPackage);
        Assert.Equal(".MainSettings", active.ForegroundActivity);

        Assert.Equal(2, active.Displays.Count);
        var virtual96 = active.Displays.Single(d => d.DisplayId == 96);
        Assert.Equal(new SizeI(1080, 720), virtual96.Size);
        Assert.Null(virtual96.CurrentFocus);
        Assert.Null(virtual96.FocusedApp);

        var main = active.Displays.Single(d => d.DisplayId == 0);
        Assert.Equal("com.android.settings", main.EffectiveApp?.Package);
    }

    [Fact]
    public void Issue9_hyperos4_back_display_and_scrcpy_display_do_not_steal_display0()
    {
        var active = DisplayFocusParser.Parse(Issue9HyperOsDeviceB);

        Assert.Equal(0, active.DisplayId);
        Assert.Equal(new SizeI(1220, 2656), active.Size);
        Assert.Equal(520, active.Density);
        Assert.Equal("com.android.settings", active.ForegroundPackage);

        Assert.Equal(3, active.Displays.Count);
        var back = active.Displays.Single(d => d.DisplayId == 1);
        Assert.Equal(new SizeI(904, 572), back.Size);
        Assert.Equal("com.xiaomi.subscreencenter", back.FocusedApp?.Package);
        Assert.True(back.FocusedApp!.IsLauncher);
        Assert.False(back.HasNonLauncherApp);
    }

    [Fact]
    public void Issue9_verbatim_snippets_without_geometry_still_resolve_display0()
    {
        const string snippetA = """
              Display: mDisplayId=96
              mCurrentFocus=null
              mFocusedApp=null
              mInputMethodWindow=null  Display: mDisplayId=0 (organized)
              mCurrentFocus=Window{5f8f5ab u0 NotificationShade}
              mFocusedApp=ActivityRecord{59830491 u0 com.android.settings/.MainSettings t4159}
              mTopFocusedDisplayId=0
            """;
        const string snippetB = """
              Display: mDisplayId=231
              mImeWindow=null
              mCurrentFocus=null
              mFocusedApp=null
              mImeWindow=null  Display: mDisplayId=1 (organized)
              mImeWindow=null
              mCurrentFocus=null
              mFocusedApp=ActivityRecord{59356904 u0 com.xiaomi.subscreencenter/.SubScreenLauncher t4}
              mImeWindow=null  Display: mDisplayId=0 (organized)
              mCurrentFocus=Window{646a490 u0 NotificationShade}
              mFocusedApp=ActivityRecord{99693139 u0 com.android.settings/.MainSettings t24521}
              mTopFocusedDisplayId=0
            """;

        Assert.Equal(0, DisplayFocusParser.Parse(snippetA).DisplayId);
        Assert.Equal("com.android.settings", DisplayFocusParser.Parse(snippetA).ForegroundPackage);
        Assert.Equal(0, DisplayFocusParser.Parse(snippetB).DisplayId);
        Assert.Equal("com.android.settings", DisplayFocusParser.Parse(snippetB).ForegroundPackage);
    }

    [Fact]
    public void Concatenated_line_prefix_before_header_belongs_to_previous_display()
    {
        const string dumpsys = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=9
              init=1920x1080 240dpi cur=1280x720 mImeWindow=null  Display: mDisplayId=0 (organized)
                init=1080x2400 420dpi cur=1080x2400
                mCurrentFocus=Window{a1b2 u0 com.game.example/.MainActivity}
                mFocusedApp=ActivityRecord{c3d4 u0 com.game.example/.MainActivity t5}
            """;

        var active = DisplayFocusParser.Parse(dumpsys);

        var prev = active.Displays.Single(d => d.DisplayId == 9);
        Assert.Equal(new SizeI(1280, 720), prev.Size);
        Assert.Equal(240, prev.Density);

        var main = active.Displays.Single(d => d.DisplayId == 0);
        Assert.Equal(new SizeI(1080, 2400), main.Size);
        Assert.Equal("com.game.example", main.CurrentFocus?.Package);
        Assert.Equal(0, active.DisplayId);
    }

    [Theory]
    [InlineData("SomeDisplay: mDisplayId=77")]
    [InlineData("mInputMethodWindow=nullDisplay: mDisplayId=77 (organized)")]
    [InlineData("I/WindowManager(123): Display: mDisplayId=77 extra log text")]
    [InlineData("  \"Display: mDisplayId=77 (organized)\"")]
    [InlineData("note: Display: mDisplayId=77 (in prose)")]
    [InlineData("Display: mDisplayId=77 extra-trailing-text")]
    public void Display_headers_in_unrelated_log_lines_are_not_matched(string unrelatedLine)
    {
        var dumpsys = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=0
                init=1080x2400 420dpi cur=1080x2400
                mCurrentFocus=Window{abc u0 com.game/.MainActivity}
                __UNRELATED__
            """.Replace("__UNRELATED__", unrelatedLine, StringComparison.Ordinal);

        var active = DisplayFocusParser.Parse(dumpsys);

        Assert.Single(active.Displays);
        Assert.Equal(0, active.Displays[0].DisplayId);
        Assert.Equal(0, active.DisplayId);
        Assert.Equal("com.game", active.ForegroundPackage);
    }

    [Fact]
    public void Scrcpy_virtual_display_is_excluded_even_with_nonlauncher_focus_and_top_focused_id()
    {
        const string dumpsys = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=82
                init=1080x720 1dpi cur=1080x720
                mBaseDisplayInfo=DisplayInfo{"scrcpy", displayId 82, FLAG_PRIVATE, real 1080 x 720}
                mCurrentFocus=Window{abc u0 com.some.game/.MainActivity}
                mFocusedApp=ActivityRecord{def u0 com.some.game/.MainActivity t2}
              Display: mDisplayId=0 (organized)
                init=1080x2400 420dpi cur=1080x2400
                mCurrentFocus=null
                mFocusedApp=ActivityRecord{ghi u0 com.miui.home/.launcher.Launcher t1}
            WINDOW MANAGER WINDOWS (dumpsys window windows)
              mTopFocusedDisplayId=82
            """;

        var active = DisplayFocusParser.Parse(dumpsys);

        Assert.Equal(0, active.DisplayId);
        Assert.True(active.Displays.Single(d => d.DisplayId == 82).IsScrcpyDisplay);
        Assert.False(active.Displays.Single(d => d.DisplayId == 0).IsScrcpyDisplay);
    }

    [Fact]
    public void Scrcpy_display_ids_from_dumpsys_display_are_excluded_from_selection()
    {
        const string windowDump = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=82
                mCurrentFocus=Window{abc u0 com.some.game/.MainActivity}
                mFocusedApp=ActivityRecord{def u0 com.some.game/.MainActivity t2}
              Display: mDisplayId=0 (organized)
                init=1080x2400 420dpi cur=1080x2400
                mFocusedApp=ActivityRecord{ghi u0 com.android.settings/.Settings t1}
            WINDOW MANAGER WINDOWS
              mTopFocusedDisplayId=82
            """;
        const string displayDump = """
            DisplayInfo{"scrcpy", displayId 82, displayGroupId 0, FLAG_PRIVATE, real 1080 x 720}
            DisplayInfo{"内置屏幕", displayId 0, displayGroupId 0, real 1080 x 2400}
            DisplayInfo{"scrcpy", displayId=83, FLAG_PRIVATE, real 904 x 572}
            """;

        var ids = DisplayFocusParser.ParseScrcpyDisplayIds(displayDump);
        Assert.Equal(new HashSet<int> { 82, 83 }, ids);

        var active = DisplayFocusParser.Parse(windowDump, preferredDisplayId: 82, dumpsysDisplay: displayDump);
        Assert.Equal(0, active.DisplayId);
        Assert.Equal("com.android.settings", active.ForegroundPackage);
        Assert.True(active.Displays.Single(d => d.DisplayId == 82).IsScrcpyDisplay);
    }

    [Fact]
    public void All_displays_being_scrcpy_virtual_displays_falls_back_to_display0()
    {
        const string windowDump = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=82
                mCurrentFocus=Window{abc u0 com.some.game/.MainActivity}
            """;

        var active = DisplayFocusParser.Parse(windowDump, dumpsysDisplay: "DisplayInfo{\"scrcpy\", displayId 82}");
        Assert.Equal(0, active.DisplayId);
    }

    [Fact]
    public void Mumu_concatenated_headers_preserve_preferred_and_top_focused_display_selection()
    {
        const string twoGames = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=0 (organized)
                init=1600x900 240dpi cur=1600x900
                mCurrentFocus=null
                mFocusedApp=ActivityRecord{111 u0 app.lawnchair/.LawnchairLauncher t2}
                mImeWindow=null  Display: mDisplayId=2 (organized)
                init=1920x1080 320dpi cur=1920x1080
                mCurrentFocus=Window{222 u0 com.hypergryph.arknights/com.u8.sdk.U8UnityContext}
                mImeWindow=null  Display: mDisplayId=4 (organized)
                init=900x1600 320dpi cur=900x1600
                mCurrentFocus=Window{404da34 u0 com.lilithgame.pgame.android.cn/com.farlightgames.igame.SplashActivity}
            WINDOW MANAGER WINDOWS (dumpsys window windows)
              mTopFocusedDisplayId=2
            """;

        Assert.Equal(4, DisplayFocusParser.Parse(twoGames, preferredDisplayId: 4).DisplayId);
        Assert.Equal(2, DisplayFocusParser.Parse(twoGames, preferredDisplayId: null).DisplayId);
        Assert.Equal(new SizeI(900, 1600), DisplayFocusParser.Parse(twoGames, preferredDisplayId: 4).Size);
    }

    [Fact]
    public async Task AdbService_GetActiveDisplayAsync_queries_dumpsys_display_only_for_non_primary_and_tolerates_failure()
    {
        const string secondaryOnlyWindow = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=82
                init=1080x720 1dpi cur=1080x720
                mCurrentFocus=Window{abc u0 com.some.game/.MainActivity}
                mFocusedApp=ActivityRecord{def u0 com.some.game/.MainActivity t2}
            """;

        var (client, fake) = FakeAdbClient.Create();
        using var svc = new AdbService(client, null, null, new ManualTimeProvider());
        fake.Devices.Add(new DeviceData { Serial = "192.168.1.10:5555", State = DeviceState.Online });

        var windowOutput = secondaryOnlyWindow;
        var failDisplayDump = false;
        fake.Shell = (_, cmd, _) =>
        {
            if (cmd == "dumpsys window")
            {
                return Task.FromResult<IEnumerable<string>>(windowOutput.Replace("\r", "", StringComparison.Ordinal).Split('\n'));
            }

            if (cmd == "dumpsys display")
            {
                if (failDisplayDump)
                {
                    throw new IOException("adb shell failed");
                }

                return Task.FromResult<IEnumerable<string>>(
                    ["  DisplayInfo{\"scrcpy\", displayId 82, displayGroupId 0, FLAG_PRIVATE, real 1080 x 720}"]);
            }

            return Task.FromResult(Enumerable.Empty<string>());
        };

        // Case 1: dumpsys window alone picks non-primary 82 -> lazily query dumpsys display and filter 82 -> Display 0.
        var active = await svc.GetActiveDisplayAsync("192.168.1.10:5555", null, Ct);
        Assert.Equal(0, active.DisplayId);
        Assert.Contains(fake.ShellLog, s => s.EndsWith(": dumpsys display", StringComparison.Ordinal));

        // Case 1b: dumpsys display fails -> gracefully return the first-pass result without throwing.
        failDisplayDump = true;
        fake.ShellLog.Clear();
        var fallback = await svc.GetActiveDisplayAsync("192.168.1.10:5555", null, Ct);
        Assert.Equal(82, fallback.DisplayId);
        Assert.Contains(fake.ShellLog, s => s.EndsWith(": dumpsys display", StringComparison.Ordinal));

        // Case 2: HyperOS Device A resolves directly to Display 0 -> dumpsys display must NOT be called.
        windowOutput = Issue9HyperOsDeviceA;
        fake.ShellLog.Clear();
        var primary = await svc.GetActiveDisplayAsync("192.168.1.10:5555", null, Ct);
        Assert.Equal(0, primary.DisplayId);
        Assert.Equal("com.android.settings", primary.ForegroundPackage);
        Assert.DoesNotContain(fake.ShellLog, s => s.EndsWith(": dumpsys display", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseScrcpyDisplayIds_handles_multiline_logical_display_blocks_and_shell_virtual_displays()
    {
        const string dump = """
            DISPLAY MANAGER (dumpsys display)
              Logical Displays:
                Display 0:
                  mPrimaryDisplayDevice="内置屏幕"
                  uniqueId="local:4630946949513469331"
                  owner android
                Display 96:
                  mPrimaryDisplayDevice=scrcpy
                  mBaseDisplayInfo=DisplayInfo{"内置屏幕", ...}
                mDisplayId=97
                  uniqueId="virtual:com.android.shell,2000,scrcpy,97"
                Display 98:
                  flags=FLAG_PRIVATE
                  owner com.android.shell (uid 2000)
                Display: mDisplayId=99
                  owner=com.android.shell
                mDisplayId = 100
                  mPrimaryDisplayDevice=DisplayDeviceInfo{"scrcpy": ...}

                Display 2:
                  mPrimaryDisplayDevice=MuMuVirtualDevice
                  uniqueId="virtual:com.mumu.player,1000,mumu,2"
                  owner com.mumu.launcher
                mDisplayId=4
                  mPrimaryDisplayDevice=com.netease.mumu.cloner
                  uniqueId="virtual:com.netease.mumu.cloner,10123,4"

              Display Devices:
                DisplayDeviceInfo{"scrcpy": uniqueId="virtual:com.android.shell,2000,scrcpy,228", type VIRTUAL, owner com.android.shell (uid 2000)}
                DisplayInfo{"scrcpy", displayId 50, displayGroupId 0, FLAG_PRIVATE, real 1080 x 720}
            """;

        var ids = DisplayFocusParser.ParseScrcpyDisplayIds(dump);

        Assert.Equal(new HashSet<int> { 50, 96, 97, 98, 99, 100 }, ids);
        Assert.DoesNotContain(0, ids);
        Assert.DoesNotContain(2, ids); // MuMu game virtual display must not be excluded
        Assert.DoesNotContain(4, ids);
        Assert.DoesNotContain(228, ids); // DisplayDeviceInfo uniqueId without logical id is not a logical display id
    }

    [Fact]
    public void Display_header_supports_default_removed_unorganized_and_multiple_tags()
    {
        foreach (var tag in new[] { "", " (organized)", " (default)", " (removed)", " (unorganized)", " (default) (unorganized)", " (custom-tag_2)" })
        {
            var dumpsys = $$"""
                WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
                  Display: mDisplayId=231
                    init=904x572 1dpi cur=904x572
                    mCurrentFocus=null
                    mFocusedApp=null
                    mImeWindow=null  Display: mDisplayId=0{{tag}}
                    init=1220x2656 520dpi cur=1220x2656
                    mCurrentFocus=Window{646a490 u0 NotificationShade}
                    mFocusedApp=ActivityRecord{99693139 u0 com.android.settings/.MainSettings t24521}
                WINDOW MANAGER WINDOWS
                  mTopFocusedDisplayId=0
                """.Replace("\r", "", StringComparison.Ordinal);

            var active = DisplayFocusParser.Parse(dumpsys);
            Assert.True(active.DisplayId == 0, $"tag='{tag}' resolved DisplayId={active.DisplayId}");
            Assert.Equal(new SizeI(1220, 2656), active.Size);
            Assert.Equal("com.android.settings", active.ForegroundPackage);
            Assert.Equal(2, active.Displays.Count);
            Assert.Null(active.Displays.Single(d => d.DisplayId == 231).FocusedApp);
        }
    }
}
