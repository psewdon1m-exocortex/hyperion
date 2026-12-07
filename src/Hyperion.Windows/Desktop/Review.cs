using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Clipboard = System.Windows.Clipboard;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Hyperion.Core;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using TextBox = System.Windows.Controls.TextBox;

namespace Hyperion.Windows.Desktop;

internal sealed partial class DesktopWindow
{
    private void ShowDiagnostics() => _ = CommandAsync(async () =>
    {
        var values = await engine.Service.ReadDiagnosticsAsync();
        var dialog = MakeDialog("Diagnostics", "Profile / " + engine.Profile.ProfileId, appChrome: true);
        var content = values.Count == 0 ? "No guarded pipeline observations are available. " + engine.Headline
            : JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true });
        Add(dialog.Panel, Text(content, 12, "Muted", mono: true), 8);
        Add(dialog.Panel, Actions([Button("Close", dialog.Window.Close)]), 12);
        dialog.Window.ShowDialog();
    });
    private void ReviewMapping(Mirror mirror) => _ = CommandAsync(async () =>
    {
        if (mirror.Configuring) return;
        if (engine.Service.SyncInProgress) { ShowDiagnostics(); return; }
        if (!engine.Service.HasGuardedMapping(mirror.Id))
        {
            var info = MakeDialog("Folder review", mirror.Path, appChrome: true);
            Add(info.Panel, Text(engine.Notice ?? "Local and Saturn files are preserved. Start synchronization to obtain a current observation before approving any reconciliation.", 13), 8);
            Add(info.Panel, Actions([Button("Close", info.Window.Close)]), 12); info.Window.ShowDialog(); return;
        }
        var review = await engine.Service.ReviewMappingAsync(mirror.Id);
        var dialog = MakeDialog("Folder review", mirror.Path, appChrome: true);
        Add(dialog.Panel, Text($"Journal records: {review.Diagnostics.InboxRecords} · lag: {review.Diagnostics.JournalLag} · retries: {review.Diagnostics.Retries}", 12, "Muted", mono: true), 8);
        Add(dialog.Panel, Text("Conflicts: " + review.Conflicts.Count, 14, bold: true), 8);
        foreach (var conflict in review.Conflicts.Take(120))
            Add(dialog.Panel, Text(conflict.RelativePath + " · " + conflict.Reason, 12, "Warning", mono: true), 4);
        Add(dialog.Panel, Text($"Quarantine preview: {review.Deletes.Operations.Count} proven absences. Approval applies only to this exact page and digest.", 13), 10);
        foreach (var failure in review.Deletes.Failures.Take(20)) Add(dialog.Panel, Text(failure.Path + " · " + failure.Error, 12, "Warning"), 4);
        var approve = Button("Review and approve quarantine", () =>
        {
            var prompt = MakeDialog("Approve quarantine", string.Join(Environment.NewLine, review.Deletes.Operations.Take(40).Select(operation => operation.Path))
                + $"\nTotal: {review.Deletes.Operations.Count}\nPlan: {review.Deletes.Digest}", appChrome: true);
            ConfirmAsync(prompt, "Approve exact plan", async () =>
            {
                await engine.Service.ApproveDeletesAsync(mirror.Id, review.Deletes.Digest); approveAfter(); return true;
            }, destructive: true);
            prompt.Window.ShowDialog();
        }, "DangerButton");
        approve.IsEnabled = review.Deletes.Operations.Count > 0;
        Add(dialog.Panel, Actions([approve, Button("Re-observe folder", () => { dialog.Window.Close(); engine.Resume(); _ = CommandAsync(() => engine.StartAsync(true)); })]), 10);
        var batches = Check("Enable negotiated small-file batches for this folder", engine.SmallBatchesEnabled(mirror.Id), enabled =>
        {
            try { engine.SetSmallBatches(mirror.Id, enabled); }
            catch (Exception error) { engine.RecordFailure(error); }
        });
        Add(dialog.Panel, batches, 10);
        Add(dialog.Panel, Actions([Button("Close", dialog.Window.Close)]), 10);
        dialog.Window.ShowDialog();
        void approveAfter() { engine.Resume(); _ = CommandAsync(() => engine.StartAsync(false)); }
    });
}
