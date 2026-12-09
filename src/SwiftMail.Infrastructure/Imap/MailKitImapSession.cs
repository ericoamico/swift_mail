using SwiftMail.Infrastructure.Security;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using SwiftMail.Core.Entities;
using SwiftMail.Core.Enums;
using SpecialFolder = SwiftMail.Core.Enums.SpecialFolder;
using SwiftMail.Core.Models;
using SwiftMail.Infrastructure.Email;

namespace SwiftMail.Infrastructure.Imap;

/// <summary>MailKit-backed IMAP session.</summary>
public sealed class MailKitImapSession : IImapSession
{
    private const int InlineImageMaxBytes = 1024 * 1024;
    private const int MaxTextPartBytes = 8 * 1024 * 1024;

    private readonly ImapClient _client;
    private readonly string _host;
    private IMailFolder? _folder;
    private int _changeCounter;

    private MailKitImapSession(ImapClient client, string host)
    {
        _client = client;
        _host = host;
    }

    public static SecureSocketOptions ToSocketOptions(ConnectionSecurity security) => security switch
    {
        ConnectionSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        // StartTls (not StartTlsWhenAvailable): fail instead of silently continuing without encryption.
        ConnectionSecurity.StartTls => SecureSocketOptions.StartTls,
        _ => throw new ArgumentOutOfRangeException(nameof(security)),
    };

    public static async Task<MailKitImapSession> ConnectAsync(Account account, MailCredentials credentials, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = 60_000 };
        var check = CertificateTrust.Shared.Attach(client, account.ImapHost, account.ImapPort, "IMAP");
        try
        {
            await client.ConnectAsync(account.ImapHost, account.ImapPort, ToSocketOptions(account.ImapSecurity), ct).ConfigureAwait(false);
            if (!client.IsSecure) throw new MailException(MailErrorKind.TlsNotSupported, $"A conexão com {account.ImapHost} não está criptografada. Conexão recusada.");
            await AuthenticateAsync(client, credentials, ct).ConfigureAwait(false);
            return new MailKitImapSession(client, account.ImapHost);
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw MailErrorMapper.Map(ex, account.ImapHost, "IMAP", check);
        }
    }

    internal static async Task AuthenticateAsync(MailService client, MailCredentials credentials, CancellationToken ct)
    {
        if (credentials.IsOAuth)
        {
            SaslMechanism mechanism;
            if (client.AuthenticationMechanisms.Contains("OAUTHBEARER") && !client.AuthenticationMechanisms.Contains("XOAUTH2"))
                mechanism = new SaslMechanismOAuthBearer(credentials.Username, credentials.AccessToken!);
            else if (client.AuthenticationMechanisms.Contains("XOAUTH2") || client.AuthenticationMechanisms.Count == 0)
                mechanism = new SaslMechanismOAuth2(credentials.Username, credentials.AccessToken!);
            else
                throw new MailException(MailErrorKind.AuthenticationFailed, "O servidor não oferece autenticação OAuth2 (XOAUTH2/OAUTHBEARER). Use autenticação por senha.");
            await client.AuthenticateAsync(mechanism, ct).ConfigureAwait(false);
        }
        else
        {
            if (string.IsNullOrEmpty(credentials.Password))
                throw new MailException(MailErrorKind.AuthenticationFailed, "Nenhuma senha armazenada para esta conta. Edite a conta e informe a senha.");
            await client.AuthenticateAsync(credentials.Username, credentials.Password, ct).ConfigureAwait(false);
        }
    }

    public bool IsConnected => _client.IsConnected && _client.IsAuthenticated;
    public bool SupportsIdle => _client.Capabilities.HasFlag(ImapCapabilities.Idle);
    public bool SupportsCondStore => _client.Capabilities.HasFlag(ImapCapabilities.CondStore);

    private IMailFolder Folder => _folder ?? throw new InvalidOperationException("Nenhuma pasta aberta.");

    public async Task<IReadOnlyList<RemoteFolder>> ListFoldersAsync(CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var ns = _client.PersonalNamespaces.Count > 0 ? _client.PersonalNamespaces[0] : new FolderNamespace('/', "");
            var folders = await _client.GetFoldersAsync(ns, StatusItems.None, false, ct).ConfigureAwait(false);
            var list = new List<RemoteFolder>();
            var seenInbox = false;
            foreach (var f in folders)
            {
                if (f.Attributes.HasFlag(FolderAttributes.NonExistent)) continue;
                var isInbox = f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) || (f.Attributes & FolderAttributes.Inbox) != 0;
                seenInbox |= isInbox;
                list.Add(new RemoteFolder(
                    f.FullName,
                    isInbox ? "Caixa de entrada" : f.Name,
                    string.IsNullOrEmpty(f.ParentFolder?.FullName) ? null : f.ParentFolder!.FullName,
                    f.DirectorySeparator == '\0' ? "/" : f.DirectorySeparator.ToString(),
                    isInbox ? SpecialFolder.Inbox : RoleFromAttributes(f.Attributes),
                    !f.Attributes.HasFlag(FolderAttributes.NoSelect),
                    true));
            }
            if (!seenInbox)
            {
                var inbox = _client.Inbox;
                list.Insert(0, new RemoteFolder(inbox.FullName, "Caixa de entrada", null, inbox.DirectorySeparator.ToString(), SpecialFolder.Inbox, true, true));
            }
            return (IReadOnlyList<RemoteFolder>)list;
        }).ConfigureAwait(false);
    }

    internal static SpecialFolder RoleFromAttributes(FolderAttributes a)
    {
        if (a.HasFlag(FolderAttributes.Inbox)) return SpecialFolder.Inbox;
        if (a.HasFlag(FolderAttributes.Sent)) return SpecialFolder.Sent;
        if (a.HasFlag(FolderAttributes.Drafts)) return SpecialFolder.Drafts;
        if (a.HasFlag(FolderAttributes.Archive)) return SpecialFolder.Archive;
        if (a.HasFlag(FolderAttributes.Junk)) return SpecialFolder.Junk;
        if (a.HasFlag(FolderAttributes.Trash)) return SpecialFolder.Trash;
        if (a.HasFlag(FolderAttributes.All)) return SpecialFolder.All;
        if (a.HasFlag(FolderAttributes.Flagged)) return SpecialFolder.Flagged;
        return SpecialFolder.None;
    }

    public async Task<RemoteFolderStatus> OpenFolderAsync(string fullName, bool writable, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var folder = fullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? _client.Inbox : await _client.GetFolderAsync(fullName, ct).ConfigureAwait(false);
            var access = writable ? FolderAccess.ReadWrite : FolderAccess.ReadOnly;
            if (_folder is not null && _folder != folder && _folder.IsOpen)
            {
                _folder.CountChanged -= OnCountChanged;
                _folder.MessageFlagsChanged -= OnFlagsChanged;
            }
            if (!folder.IsOpen || folder.Access < access)
                await folder.OpenAsync(access, ct).ConfigureAwait(false);
            if (_folder != folder)
            {
                folder.CountChanged += OnCountChanged;
                folder.MessageFlagsChanged += OnFlagsChanged;
            }
            _folder = folder;
            uint uidNext;
            if (folder.UidNext is { } next) uidNext = next.Id;
            else
            {
                var all = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
                uidNext = all.Count == 0 ? 1 : all.Max(u => u.Id) + 1;
            }
            return new RemoteFolderStatus(folder.UidValidity, uidNext, folder.HighestModSeq, folder.Count, SupportsCondStore && folder.HighestModSeq > 0);
        }).ConfigureAwait(false);
    }

    private void OnCountChanged(object? sender, EventArgs e) => Interlocked.Increment(ref _changeCounter);
    private void OnFlagsChanged(object? sender, MessageFlagsChangedEventArgs e) => Interlocked.Increment(ref _changeCounter);

    public async Task<IReadOnlyList<uint>> SearchUidsAsync(uint minUid, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var query = minUid <= 1 ? SearchQuery.All : SearchQuery.Uids(new UniqueIdRange(new UniqueId(minUid), UniqueId.MaxValue));
            var uids = await Folder.SearchAsync(query, ct).ConfigureAwait(false);
            return (IReadOnlyList<uint>)uids.Select(u => u.Id).Where(u => u >= minUid).OrderBy(u => u).ToList();
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteMessageSummary>> FetchSummariesAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        if (uids.Count == 0) return Array.Empty<RemoteMessageSummary>();
        return await Wrap(async () =>
        {
            var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags
                | MessageSummaryItems.InternalDate | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.References);
            var list = new List<RemoteMessageSummary>(uids.Count);
            foreach (var chunk in uids.Chunk(200))
            {
                var summaries = await Folder.FetchAsync(chunk.Select(u => new UniqueId(u)).ToList(), request, ct).ConfigureAwait(false);
                list.AddRange(summaries.Select(ToSummary));
            }
            return (IReadOnlyList<RemoteMessageSummary>)list;
        }).ConfigureAwait(false);
    }

    private static RemoteMessageSummary ToSummary(IMessageSummary s)
    {
        var env = s.Envelope;
        var from = env?.From.Mailboxes.FirstOrDefault() ?? env?.Sender.Mailboxes.FirstOrDefault();
        var flags = s.Flags ?? MessageFlags.None;
        return new RemoteMessageSummary
        {
            Uid = s.UniqueId.Id,
            MessageId = ComposeHelpers.NormalizeMessageId(env?.MessageId),
            InReplyTo = ComposeHelpers.NormalizeMessageId(env?.InReplyTo),
            References = s.References is { Count: > 0 } refs ? string.Join(' ', refs.Select(r => $"<{r}>")) : null,
            Subject = env?.Subject ?? "",
            FromName = from?.Name ?? "",
            FromAddress = from?.Address ?? "",
            To = AddressHelper.Format(env?.To),
            Cc = AddressHelper.Format(env?.Cc),
            Bcc = AddressHelper.Format(env?.Bcc),
            ReplyTo = AddressHelper.Format(env?.ReplyTo),
            Date = env?.Date ?? s.InternalDate ?? DateTimeOffset.UnixEpoch,
            Size = s.Size ?? 0,
            Seen = flags.HasFlag(MessageFlags.Seen),
            Flagged = flags.HasFlag(MessageFlags.Flagged),
            Answered = flags.HasFlag(MessageFlags.Answered),
            Draft = flags.HasFlag(MessageFlags.Draft),
            Deleted = flags.HasFlag(MessageFlags.Deleted),
            HasAttachments = s.Body is not null && EnumerateLeaves(s.Body).Any(p => IsRealAttachment(p)),
        };
    }

    public async Task<IReadOnlyList<RemoteFlags>> FetchFlagsAsync(IReadOnlyList<uint> uids, ulong? changedSince, CancellationToken ct)
    {
        if (uids.Count == 0) return Array.Empty<RemoteFlags>();
        return await Wrap(async () =>
        {
            var list = new List<RemoteFlags>();
            foreach (var chunk in uids.Chunk(500))
            {
                var request = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | (changedSince is null ? 0 : MessageSummaryItems.ModSeq));
                if (changedSince is { } modseq) request.ChangedSince = modseq;
                var summaries = await Folder.FetchAsync(chunk.Select(u => new UniqueId(u)).ToList(), request, ct).ConfigureAwait(false);
                foreach (var s in summaries)
                {
                    var f = s.Flags ?? MessageFlags.None;
                    list.Add(new RemoteFlags(s.UniqueId.Id, f.HasFlag(MessageFlags.Seen), f.HasFlag(MessageFlags.Flagged), f.HasFlag(MessageFlags.Answered),
                        f.HasFlag(MessageFlags.Draft), f.HasFlag(MessageFlags.Deleted)));
                }
            }
            return (IReadOnlyList<RemoteFlags>)list;
        }).ConfigureAwait(false);
    }

    internal static IEnumerable<BodyPartBasic> EnumerateLeaves(BodyPart part)
    {
        switch (part)
        {
            case BodyPartMultipart multi:
                foreach (var child in multi.BodyParts)
                    foreach (var leaf in EnumerateLeaves(child)) yield return leaf;
                break;
            case BodyPartBasic basic:
                yield return basic;
                break;
        }
    }

    private static bool IsRealAttachment(BodyPartBasic p)
    {
        if (p.IsAttachment) return true;
        if (p is BodyPartMessage) return true;
        if (p.ContentType.IsMimeType("text", "*")) return false;
        if (p.ContentType.IsMimeType("image", "*") && !string.IsNullOrEmpty(p.ContentId)) return false; // inline image
        if (p.ContentType.IsMimeType("application", "pgp-signature") || p.ContentType.IsMimeType("application", "pkcs7-signature")) return false;
        return !string.IsNullOrEmpty(p.FileName) || !string.IsNullOrEmpty(p.ContentType.Name);
    }

    public async Task<RemoteBody> FetchBodyAsync(uint uid, string inlineImageCacheDirectory, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var id = new UniqueId(uid);
            var summaries = await Folder.FetchAsync(new[] { id }, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct).ConfigureAwait(false);
            var s = summaries.FirstOrDefault() ?? throw new MailException(MailErrorKind.ServerRejected, "A mensagem não existe mais no servidor.");
            string? text = null, html = null;
            if (s.TextBody is { } tp && tp.Octets <= MaxTextPartBytes && await Folder.GetBodyPartAsync(id, tp, ct).ConfigureAwait(false) is TextPart t)
                text = t.Text;
            if (s.HtmlBody is { } hp && hp.Octets <= MaxTextPartBytes && await Folder.GetBodyPartAsync(id, hp, ct).ConfigureAwait(false) is TextPart h)
                html = h.Text;

            var attachments = new List<Attachment>();
            if (s.Body is not null)
            {
                var bodySpecs = new HashSet<string?> { s.TextBody?.PartSpecifier, s.HtmlBody?.PartSpecifier };
                foreach (var leaf in EnumerateLeaves(s.Body))
                {
                    if (bodySpecs.Contains(leaf.PartSpecifier)) continue;
                    var isInlineImage = !leaf.IsAttachment && !string.IsNullOrEmpty(leaf.ContentId) && leaf.ContentType.IsMimeType("image", "*");
                    if (!isInlineImage && !IsRealAttachment(leaf)) continue;
                    var name = leaf.FileName ?? leaf.ContentType.Name;
                    if (string.IsNullOrWhiteSpace(name))
                        name = leaf is BodyPartMessage ? "mensagem.eml" : $"parte-{leaf.PartSpecifier}{GuessExtension(leaf.ContentType.MimeType)}";
                    var att = new Attachment
                    {
                        FileName = AttachmentPolicy.SafeFileName(name),
                        ContentType = leaf.ContentType.MimeType,
                        Size = leaf.Octets,
                        PartSpecifier = leaf.PartSpecifier,
                        ContentId = leaf.ContentId?.Trim('<', '>'),
                        IsInline = isInlineImage,
                    };
                    var referenced = html is not null && att.ContentId is not null && html.Contains("cid:" + att.ContentId, StringComparison.OrdinalIgnoreCase);
                    if (isInlineImage && referenced && leaf.Octets <= InlineImageMaxBytes)
                    {
                        Directory.CreateDirectory(inlineImageCacheDirectory);
                        var path = Path.Combine(inlineImageCacheDirectory, $"inline-{uid}-{att.PartSpecifier.Replace('.', '_')}-{att.FileName}");
                        if (await Folder.GetBodyPartAsync(id, leaf, ct).ConfigureAwait(false) is MimePart mp && mp.Content is not null)
                        {
                            await using var fs = File.Create(path);
                            await mp.Content.DecodeToAsync(fs, ct).ConfigureAwait(false);
                            att.LocalPath = path;
                        }
                    }
                    attachments.Add(att);
                }
            }
            return new RemoteBody { Text = text, Html = html, Attachments = attachments };
        }).ConfigureAwait(false);
    }

    private static string GuessExtension(string mime) => mime.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "application/pdf" => ".pdf",
        "text/calendar" => ".ics",
        "message/rfc822" => ".eml",
        _ => ".bin",
    };

    public async Task DownloadPartAsync(uint uid, string partSpecifier, Stream destination, CancellationToken ct)
    {
        await Wrap(async () =>
        {
            var id = new UniqueId(uid);
            var summaries = await Folder.FetchAsync(new[] { id }, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct).ConfigureAwait(false);
            var s = summaries.FirstOrDefault() ?? throw new MailException(MailErrorKind.ServerRejected, "A mensagem não existe mais no servidor.");
            var part = (s.Body is null ? null : EnumerateLeaves(s.Body).FirstOrDefault(p => p.PartSpecifier == partSpecifier))
                ?? throw new MailException(MailErrorKind.ServerRejected, "O anexo não foi encontrado na mensagem.");
            var entity = await Folder.GetBodyPartAsync(id, part, ct).ConfigureAwait(false);
            switch (entity)
            {
                case MimePart mp when mp.Content is not null:
                    await mp.Content.DecodeToAsync(destination, ct).ConfigureAwait(false);
                    break;
                case MessagePart msg when msg.Message is not null:
                    await msg.Message.WriteToAsync(destination, ct).ConfigureAwait(false);
                    break;
                default:
                    await entity.WriteToAsync(destination, true, ct).ConfigureAwait(false);
                    break;
            }
            return 0;
        }).ConfigureAwait(false);
    }

    public async Task SetFlagsAsync(IReadOnlyList<uint> uids, FlagKind flag, bool add, CancellationToken ct)
    {
        if (uids.Count == 0) return;
        await Wrap(async () =>
        {
            var flags = flag switch { FlagKind.Seen => MessageFlags.Seen, FlagKind.Flagged => MessageFlags.Flagged, _ => MessageFlags.Deleted };
            var request = new StoreFlagsRequest(add ? StoreAction.Add : StoreAction.Remove, flags) { Silent = true };
            await Folder.StoreAsync(uids.Select(u => new UniqueId(u)).ToList(), request, ct).ConfigureAwait(false);
            return 0;
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<uint, uint>> MoveAsync(IReadOnlyList<uint> uids, string destinationFullName, CancellationToken ct)
    {
        if (uids.Count == 0) return new Dictionary<uint, uint>();
        return await Wrap(async () =>
        {
            var dest = destinationFullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? _client.Inbox : await _client.GetFolderAsync(destinationFullName, ct).ConfigureAwait(false);
            var map = await Folder.MoveToAsync(uids.Select(u => new UniqueId(u)).ToList(), dest, ct).ConfigureAwait(false);
            var result = new Dictionary<uint, uint>();
            if (map is not null)
                for (var i = 0; i < Math.Min(map.Source.Count, map.Destination.Count); i++) result[map.Source[i].Id] = map.Destination[i].Id;
            return (IReadOnlyDictionary<uint, uint>)result;
        }).ConfigureAwait(false);
    }

    public async Task ExpungeAsync(IReadOnlyList<uint> uids, CancellationToken ct)
    {
        if (uids.Count == 0) return;
        await Wrap(async () =>
        {
            var list = uids.Select(u => new UniqueId(u)).ToList();
            await Folder.StoreAsync(list, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }, ct).ConfigureAwait(false);
            if (_client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) await Folder.ExpungeAsync(list, ct).ConfigureAwait(false);
            else await Folder.ExpungeAsync(ct).ConfigureAwait(false);
            return 0;
        }).ConfigureAwait(false);
    }

    public async Task<uint?> AppendAsync(string folderFullName, MimeMessage message, bool seen, bool draft, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var folder = await _client.GetFolderAsync(folderFullName, ct).ConfigureAwait(false);
            var flags = (seen ? MessageFlags.Seen : MessageFlags.None) | (draft ? MessageFlags.Draft : MessageFlags.None);
            var uid = await folder.AppendAsync(new AppendRequest(message, flags), ct).ConfigureAwait(false);
            return uid?.Id;
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<uint>> SearchAsync(SearchCriteria c, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            SearchQuery query = SearchQuery.All;
            void And(SearchQuery q) => query = ReferenceEquals(query, SearchQuery.All) ? q : query.And(q);
            if (!string.IsNullOrWhiteSpace(c.Text)) And(SearchQuery.MessageContains(c.Text.Trim()));
            if (!string.IsNullOrWhiteSpace(c.From)) And(SearchQuery.FromContains(c.From.Trim()));
            if (!string.IsNullOrWhiteSpace(c.To)) And(SearchQuery.ToContains(c.To.Trim()).Or(SearchQuery.CcContains(c.To.Trim())));
            if (!string.IsNullOrWhiteSpace(c.Subject)) And(SearchQuery.SubjectContains(c.Subject.Trim()));
            if (!string.IsNullOrWhiteSpace(c.Body)) And(SearchQuery.BodyContains(c.Body.Trim()));
            if (c.Since is { } since) And(SearchQuery.DeliveredAfter(since.Date.AddDays(-1)).Or(SearchQuery.DeliveredOn(since.Date)));
            if (c.Until is { } until) And(SearchQuery.DeliveredBefore(until.Date.AddDays(1)));
            if (c.Read == ReadFilter.Read) And(SearchQuery.Seen);
            if (c.Read == ReadFilter.Unread) And(SearchQuery.NotSeen);
            var uids = await Folder.SearchAsync(query, ct).ConfigureAwait(false);
            return (IReadOnlyList<uint>)uids.Select(u => u.Id).OrderByDescending(u => u).ToList();
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<uint>> SearchHeaderAsync(string header, string value, CancellationToken ct)
    {
        return await Wrap(async () =>
        {
            var uids = await Folder.SearchAsync(SearchQuery.HeaderContains(header, value), ct).ConfigureAwait(false);
            return (IReadOnlyList<uint>)uids.Select(u => u.Id).ToList();
        }).ConfigureAwait(false);
    }

    public async Task<MimeMessage> GetMessageAsync(uint uid, CancellationToken ct)
        => await Wrap(() => Folder.GetMessageAsync(new UniqueId(uid), ct)).ConfigureAwait(false);

    public async Task<bool> IdleAsync(CancellationToken done, CancellationToken ct)
    {
        var before = Volatile.Read(ref _changeCounter);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(done);
        void Stop(object? s, EventArgs e) { try { linked.Cancel(); } catch (ObjectDisposedException) { } }
        Folder.CountChanged += Stop;
        try
        {
            await Wrap(async () => { await _client.IdleAsync(linked.Token, ct).ConfigureAwait(false); return 0; }).ConfigureAwait(false);
        }
        finally
        {
            Folder.CountChanged -= Stop;
        }
        return Volatile.Read(ref _changeCounter) != before;
    }

    public async Task NoOpAsync(CancellationToken ct) => await Wrap(async () => { await _client.NoOpAsync(ct).ConfigureAwait(false); return 0; }).ConfigureAwait(false);

    private async Task<T> Wrap<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not MailException)
        {
            throw MailErrorMapper.Map(ex, _host, "IMAP");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _client.DisconnectAsync(true, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best effort.
        }
        _client.Dispose();
    }
}
