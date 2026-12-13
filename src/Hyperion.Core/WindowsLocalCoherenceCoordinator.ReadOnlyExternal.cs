namespace Hyperion.Core;

internal enum ReadOnlyNativeStatus { Ready, Verifying, RequiresAudit, Advancing }

public sealed partial class WindowsLocalCoherenceCoordinator
{
    internal string NativeProofPhase { get; private set; } = "ObserveJournal";
    internal string? NativeProofReason { get; private set; }
    internal int? NativeProofWin32Error { get; private set; }
    internal Action? ExternalHardlinkCountRead { get; set; }
    internal async Task<ReadOnlyNativeStatus> QualifyReadOnlyExternalAsync(LocalSourceJournalSession session,
        string coherence, CancellationToken ct)
    {
        await _serial.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NativeProofPhase="ReadRetainedClaims";NativeProofReason=null;NativeProofWin32Error=null;
            await RequireNativeRootBinding(session, ct);
            if (await session.IsReadOnlyCoherenceQualifiedAsync(coherence, ct)) return ReadOnlyNativeStatus.Ready;
            // Each poll has bounded witness and transaction sizes. A busy
            // unrelated writer may defer this proof without replacing the
            // subscription. Folder events and periodic byte audits stay live.
            var progressed = false;
            var maximumFiles=128;
            for (var prefix = 0; prefix < 8; prefix++)
            {
                ct.ThrowIfCancellationRequested();
                var installed = false;
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var claims = await session.ReadOnlyExternalClaimsAsync(coherence, long.MaxValue, ct,maximumFiles);
                    if (claims is null) { NativeProofReason="MembershipRequiresAudit";return ReadOnlyNativeStatus.RequiresAudit; }
                    try
                    {
                        NativeProofPhase="OpenCurrentMembership";
                        using var proof = claims.Files.Count == 0 ? null : WindowsOutsideHardlinkProof.OpenReadOnlyHints(RootProof, claims.Files, ct,ExternalHardlinkCountRead);
                        if (proof is not null)
                        {
                            if (ExternalHardlinkProofOpened is not null) await ExternalHardlinkProofOpened(ct);
                            await ValidateObservedBoundary(session, await session.ReadStateAsync(ct), await _journal.QueryAsync(ct), ct);
                            // Qualify the already observed finite boundary.
                            // Current link count/USN/alias guards are validated
                            // again inside installation. Later OS events remain
                            // unread for the next capture, never acknowledged.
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
                        NativeProofPhase="InstallQualifiedPrefix";
                        if (await session.InstallReadOnlyExternalCutAsync(claims, proof, ct))
                        {
                            NativeProofReason=null;NativeProofWin32Error=null;
                            if (await session.IsReadOnlyCoherenceQualifiedAsync(coherence, ct)) return ReadOnlyNativeStatus.Ready;
                            progressed = installed = true;
                            break;
                        }
                        NativeProofReason="WitnessChanged";
                    }
                    catch (LocalSourceGapException) { throw; }
                    catch (IOException error) when (WindowsOutsideHardlinkProof.IsInsideMembership(error))
                    { NativeProofReason="InsideHardlinkMembership";return ReadOnlyNativeStatus.RequiresAudit; }
                    catch (WindowsOutsideHardlinkProof.CapacityException)
                    {
                        NativeProofReason="NativeWitnessCapacity";
                        // Shrink this ordered, digest-checked prefix instead of
                        // resetting a valid subscription because foreign files
                        // happen to have many aliases. The 4096-alias total is
                        // unchanged and one file is bounded by NTFS's 1024 links.
                        if(claims.Files.Count>1){maximumFiles=Math.Max(1,claims.Files.Count/2);continue;}
                        return ReadOnlyNativeStatus.RequiresAudit;
                    }
                    catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 5 or 50)
                    { NativeProofReason="NativeMembershipUnavailable";NativeProofWin32Error=error.NativeErrorCode;return ReadOnlyNativeStatus.RequiresAudit; }
                    catch (IOException error) { NativeProofReason=WindowsOutsideHardlinkProof.FailureCode(error); /* Keep the exact UNKNOWN. */ }
                    catch (System.ComponentModel.Win32Exception error)
                    { NativeProofReason="NativeMembershipUnavailable";NativeProofWin32Error=error.NativeErrorCode; }
                }
                if (!installed) return progressed ? ReadOnlyNativeStatus.Advancing : ReadOnlyNativeStatus.Verifying;
            }
            return ReadOnlyNativeStatus.Advancing;
        }
        finally { _serial.Release(); }
    }
}
