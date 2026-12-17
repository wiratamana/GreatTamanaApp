using GTA.Tools.Impl.Teams.Native;

// Headless native Teams call probe. No window, no web view.
//   GTA.Teams.NativeProbe.exe [seconds] [nodata] [name suffix]
//     seconds      how long to stay in the call (default 25)
//     nodata       join from the link only (no meeting code / passcode)
//     name suffix  text added to our display name, e.g. "[GTA text-only]"
int wait = args.Length > 0 && int.TryParse(args[0], out int w) ? w : 25;
if (args.Length > 1 && args[1].Equals("nodata", StringComparison.OrdinalIgnoreCase)) Environment.SetEnvironmentVariable("PROBE_NODATA", "1");
if (args.Length > 2) Environment.SetEnvironmentVariable("PROBE_SUFFIX", " " + args[2]);
return await TeamsNativeProbe.RunAsync(wait, Console.WriteLine);
