# Free and disposable email domain snapshot

EQM uses the [`willwhite/freemail`](https://github.com/willwhite/freemail) `free.txt`
and `disposable.txt` lists only to hide and reject the **No pop-up from this domain**
action for shared email providers. The data does not mark mail as spam and is not
used to reject addresses. An individual sender can still be excluded.

The bundled snapshot is from commit
`5d69d4e6f03564c9083e3b669228479ba7d520f6` (see
`QuickMail/Assets/EmailDomains/UPSTREAM-COMMIT.txt`). It contains 4,462 valid
free-provider domains and 88,173 valid disposable-provider domains. Invalid
entries are discarded by the update script. Data and the upstream ISC license
are embedded in EQM, so startup and checks never contact GitHub. The upstream
lists are maintained by a third party and can contain omissions or
misclassifications; a domain not listed is not thereby proved corporate.

To refresh the snapshot, inspect the upstream changes and run
`scripts/Update-FreemailData.ps1 -Commit <40-character commit SHA>` before
building. The script validates both downloads and minimum list sizes before
replacing the local snapshots. Review the resulting diff and update the counts
in this file. The upstream ISC license text is preserved at
`QuickMail/Assets/EmailDomains/LICENSE.freemail`.
