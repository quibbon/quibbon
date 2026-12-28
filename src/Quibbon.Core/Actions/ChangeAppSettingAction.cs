using Quibbon.Platform;

namespace Quibbon.Actions;

/// <summary>Changes one listed value in a configuration file. The old file is backed up, and put back when the check or restart fails.</summary>
public sealed class ChangeAppSettingAction(Settings settings, IServiceManager services, IProcessRunner runner, string backupPath, TimeProvider clock) : IServerAction
{
    private List<AppSetting> All => settings.Harness.AppSettings;

    public string Name => "change_app_setting";
    public string Description => "Changes one application setting to a new value.";

    public IReadOnlyList<Parameter> Parameters =>
    [
        new("setting", $"Which setting: {string.Join("; ", All.Select(s => $"{s.Name} = {s.Description} (allowed: {s.Allowed}{(s.Min is { } min ? $", from {min}" : "")}{(s.Max is { } max ? $", up to {max}" : "")})"))}", All.Select(s => s.Name).ToList()),
        new("value", "The new value"),
    ];

    public async Task<ActionPlan> PlanAsync(Arguments arguments, ActionContext context, CancellationToken cancellation)
    {
        var setting = All.First(s => s.Name == arguments["setting"]);
        var value = arguments["value"];
        using var content = new StreamReader(TrustedFile.Open(setting.File, FileAccess.Read));
        var text = await content.ReadToEndAsync(cancellation);
        var old = ConfigEditor.Read(setting, text);
        _ = ConfigEditor.Replace(setting, text, value);
        if (old == value) throw new RejectedException($"{setting.Name} is already {value}.");

        var preview = $"Change {setting.Name} in {setting.File} from {old} to {value}." +
            (setting.Validate.Count > 0 ? $"\nThen check it with: {string.Join(' ', setting.Validate)}" : "") +
            (setting.RestartService.Length > 0 ? $"\nThen restart the {ServiceNames.Describe(setting.RestartService)}." : "") +
            "\nIf a step fails, the old file is put back.";
        return new ActionPlan(preview, token => ExecuteAsync(setting, value, token));
    }

    private async Task<string> ExecuteAsync(AppSetting setting, string value, CancellationToken cancellation)
    {
        var original = await TrustedFile.ReadAsync(setting.File, cancellation);
        Directory.CreateDirectory(backupPath);
        var backup = Path.Combine(backupPath, $"{clock.GetUtcNow():yyyyMMdd-HHmmssfff}-{Path.GetFileName(setting.File)}");
        await File.WriteAllBytesAsync(backup, original, cancellation);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var restarting = false;
        try
        {
            using (var reader = new StreamReader(new MemoryStream(original), detectEncodingFromByteOrderMarks: true))
            {
                var changed = ConfigEditor.Replace(setting, await reader.ReadToEndAsync(cancellation), value);
                // Written in place, not swapped, so the file keeps its owner, its permissions and any link that points to it.
                var preamble = reader.CurrentEncoding.GetPreamble();
                var hadPreamble = preamble.Length > 0 && original.AsSpan().StartsWith(preamble);
                await TrustedFile.WriteAsync(setting.File, [.. hadPreamble ? preamble : [], .. reader.CurrentEncoding.GetBytes(changed)]);
            }

            if (setting.Validate.Count > 0)
            {
                var check = await runner.RunAsync(setting.Validate[0], setting.Validate.Skip(1).ToList(), TimeSpan.FromSeconds(60), cancellation);
                if (check.ExitCode != 0) throw new ActionFailedException($"The check failed: {Text.Truncate(check.Combined, 500)}");
            }

            if (setting.RestartService.Length > 0)
            {
                restarting = true;
                await services.RestartAsync(setting.RestartService, cancellation);
            }
        }
        catch (Exception e)
        {
            // Whatever went wrong, cancellation included, the server must not be left with a half-applied change.
            var note = "The old file was put back.";
            try
            {
                await TrustedFile.WriteAsync(setting.File, original);
            }
            catch (Exception second) when (second is IOException or UnauthorizedAccessException)
            {
                throw new ActionFailedException($"{setting.Name} may be changed. {e.Message} The old file could not be put back: {second.Message} It is saved as {backup}.");
            }

            if (restarting)
            {
                try
                {
                    await services.RestartAsync(setting.RestartService, CancellationToken.None);
                    note += $" {setting.RestartService} runs with it again.";
                }
                catch (ProcessFailedException second)
                {
                    note += $" {setting.RestartService} still does not start: {second.Message}";
                }
            }

            throw new ActionFailedException($"{setting.Name} was not changed. {e.Message} {note}");
        }

        return $"{setting.Name} is now {value}. The old file is saved as {backup}.";
    }
}
