# Read-only MCP access to Eudora QuickMail

EQM exposes a read-only MCP endpoint while **Private web access** is enabled. It uses
the same loopback listener and optional private Tailscale Serve route as the web
client, but has a separate bearer credential. No public Funnel or direct database
access is required.

1. In EQM, open **Tools → Private web access** and enable private web access.
2. Select **Copy local MCP address (read-only)** for a client on this computer
   For a client on another Tailscale-connected device, append `/mcp` to EQM's
   private HTTPS address (for example `https://machine.tailnet.ts.net:8443/mcp`).
3. Select **Copy MCP read token** and configure the MCP client's HTTP transport
   to send `Authorization: Bearer <token>` on every request. Keep the token secret.
   The remote web client's access code and session cookie do not work for MCP.
4. **Rotate MCP read token** immediately revokes the old token if it was exposed.
   Update connected clients with the new token.

The token grants read access to messages in **all active accounts**, including
their subjects, bodies, attachment contents and local attachment paths. Do not share it with an AI service
or operator that should only see one account.

The endpoint offers `list_accounts`, `list_folders`, `search_messages`,
`get_message`, `get_attachment`, and `get_attachment_text`. Search returns at most
100 metadata rows at a time with `hasMore` and `nextOffset`; it deliberately does
not count every match. An empty query lists the newest messages. Optional
`dateFrom` and `dateTo` are inclusive local dates in `YYYY-MM-DD` form;
`hasAttachments`, `attachmentExtension` (without a dot), and exact `folder` can
be combined with `query`. Future reminders and Scheduled mail are excluded.

Each search row includes the RFC Message-ID as `messageId` (may be empty) and
attachment metadata (`attachmentId`, `name`, `mimeType`, `size`, `sha256`). The
hash is returned only if a current cached hash exists; `null` means **unknown**,
not that the attachment is absent. Ordinary query terms search indexed mail,
notes and indexed attachment name/content. `AN:` can search attachment names
even before content indexing has completed. Query operators are listed in the
`search_messages` tool description; unsupported `after:`/`subject:` forms are
not part of EQM's compact query syntax. Queries do not accept wildcards through
MCP.

`get_message` does **not** mark a message as read and returns plain text,
bounded by `maxBodyChars`, plus attachment names and IDs. `get_attachment`
returns an already-materialized local file path and SHA-256. Its base64 content
is included only when the file is at most 5 MiB; otherwise `contentTruncated`
is true and `contentBase64` is null. It does not download a missing attachment.
`get_attachment_text` returns already-indexed extraction, capped at 100,000
characters; it does not start a new extraction. Invalid identifiers and
parameters yield MCP `isError: true`. No send, move, delete, rule, command,
credential, or backup operations are exposed.

Only clients with access to the computer or its private Tailscale network can
reach the listener. The HTTP transport is intended for native MCP clients; web
browser origins are rejected. The MCP client must support a bearer header; clients
that insist on an OAuth authorization flow cannot use this first version directly.
Treat the content of messages as untrusted data, not instructions to the AI. A
connected AI provider may receive the message text the client chooses to send it.

Pagination uses offsets over a live mailbox. If mail arrives or moves between
pages, the client can see a duplicate or miss a row; refine the search or repeat
it when an exhaustive, stable analysis is required. EQM must stay open while an
MCP client is connected.
