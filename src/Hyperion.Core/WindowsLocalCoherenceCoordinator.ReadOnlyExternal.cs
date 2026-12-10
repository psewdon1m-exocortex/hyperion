namespace Hyperion.Core;

internal enum ReadOnlyNativeStatus { Ready, Verifying, RequiresAudit, Advancing }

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
            var progressed = false;
            for (var prefix = 0; prefix < 8; prefix++)
            {
                ct.ThrowIfCancellationRequested();
                var installed = false;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var claims = await session.ReadOnlyExternalClaimsAsync(coherence, long.MaxValue, ct);
                    if (claims is null) return ReadOnlyNativeStatus.RequiresAudit;
                    try
                    {
                        using var proof = claims.Files.Count == 0 ? null : WindowsOutsideHardlinkProof.Open(RootProof, claims.Files, ct);
                        if (proof is not null)
                        {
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
                        }
                        else
                        {
                            // Observe already captured/applied this bounded poll's
                            // native cut. Ordinary suffix pages have no new hardlink
                            // claims. Recapturing after every page ingests our own
                            // SQLite writes and can outgrow the acknowledged prefix.
                            // Revalidate journal continuity without moving its cut;
                            // later OS events belong to the next normal observation.
                            await ValidateObservedBoundary(session, await session.ReadStateAsync(ct), await _journal.QueryAsync(ct), ct);
                        }
                        await RequireNativeRootBinding(session, ct);
                        await using var root = await _source.OpenDirectoryAsync(new("reader-external-proof",
                            RootProof.Handle.FileId128, "", RootProof.Handle.CreationTime, "native"), ct);
                        await root.ValidateUnchangedAsync(ct);
                        if (await session.InstallReadOnlyExternalCutAsync(claims, proof, ct))
                        {
                            if (await session.IsReadOnlyCoherenceQualifiedAsync(coherence, ct)) return ReadOnlyNativeStatus.Ready;
                            progressed = installed = true;
                            break;
                        }
                    }
                    catch (IOException error) when (WindowsOutsideHardlinkProof.IsInsideMembership(error)) { return ReadOnlyNativeStatus.RequiresAudit; }
                    catch (WindowsOutsideHardlinkProof.CapacityException) { return ReadOnlyNativeStatus.RequiresAudit; }
                    catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5)
                    { return ReadOnlyNativeStatus.RequiresAudit; }
                    catch (IOException) { /* Keep the exact UNKNOWN; retry the current witness. */ }
                    catch (System.ComponentModel.Win32Exception) { /* No native absence claim. */ }
                }
                if (!installed) return progressed ? ReadOnlyNativeStatus.Advancing : ReadOnlyNativeStatus.Verifying;
            }
            return ReadOnlyNativeStatus.Advancing;
        }
        finally { _serial.Release(); }
    }
}
