namespace Hyperion.Core;

internal enum ReadOnlyNativeStatus { Ready, Verifying, RequiresAudit }

public sealed partial class WindowsLocalCoherenceCoordinator
{
    internal async Task<ReadOnlyNativeStatus> QualifyReadOnlyExternalAsync(LocalSourceJournalSession session,
        string coherence, CancellationToken ct)
    {
        await _serial.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await RequireNativeRootBinding(session, ct);
            if (await session.IsReadOnlyCoherenceQualifiedAsync(coherence, ct)) return ReadOnlyNativeStatus.Ready;
            // Each poll has bounded witness and transaction sizes. A busy
            // unrelated writer may defer this proof without replacing the
            // subscription. Folder events and periodic byte audits stay live.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var claims = await session.ReadOnlyExternalClaimsAsync(coherence, long.MaxValue, ct);
                if (claims is null) return ReadOnlyNativeStatus.RequiresAudit;
                try
                {
                    using var proof = claims.Files.Count == 0 ? null : WindowsOutsideHardlinkProof.Open(RootProof, claims.Files, ct);
                    if (ExternalHardlinkProofOpened is not null) await ExternalHardlinkProofOpened(ct);
                    await CaptureThrough(session, await _journal.QueryAsync(ct), ct);
                    while (true)
                    {
                        var state = await session.ReadCoherenceAsync(coherence, ct);
                        var source = await session.ReadStateAsync(ct);
                        if (state.AppliedUsn >= source.Cursor.NextReadUsn) break;
                        var applied = await session.ApplyNextCoherenceAsync(coherence, state.AppliedUsn, ct);
                        if (applied.AppliedUsn <= state.AppliedUsn)
                            throw new LocalSourceGapException("CoherenceNoProgress", "Read-only native witness cannot skip retained evidence.");
                    }
                    await RequireNativeRootBinding(session, ct);
                    await using var root = await _source.OpenDirectoryAsync(new("reader-external-proof",
                        RootProof.Handle.FileId128, "", RootProof.Handle.CreationTime, "native"), ct);
                    await root.ValidateUnchangedAsync(ct);
                    if (await session.InstallReadOnlyExternalCutAsync(claims, proof, ct))
                        return await session.IsReadOnlyCoherenceQualifiedAsync(coherence, ct)
                            ? ReadOnlyNativeStatus.Ready : ReadOnlyNativeStatus.Verifying;
                }
                catch (IOException error) when (WindowsOutsideHardlinkProof.IsInsideMembership(error)) { return ReadOnlyNativeStatus.RequiresAudit; }
                catch (WindowsOutsideHardlinkProof.CapacityException) { return ReadOnlyNativeStatus.RequiresAudit; }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
                { return ReadOnlyNativeStatus.RequiresAudit; }
                catch (IOException) { /* Keep the exact UNKNOWN; retry the current witness. */ }
                catch (System.ComponentModel.Win32Exception) { /* No native absence claim. */ }
            }
            return ReadOnlyNativeStatus.Verifying;
        }
        finally { _serial.Release(); }
    }
}
