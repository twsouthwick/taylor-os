using System.Buffers;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Mail;

internal enum MessageBodyStatus { Saved, Failed, NotFound }

/// <summary>
/// The saved plain-text body of one synced message, per owner, mailbox and provider message ID, apart from the folders or
/// labels the message is in. It exists only while the message is in the Inbox, a watched folder or Sent, and is removed with
/// the account. The body is protected and is untrusted provider text: it is never logged or sent to AI.
/// </summary>
internal sealed class MessageBodyRecord : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public string MailboxAlias { get; set; } = null!;
    public string ProviderMessageId { get; set; } = null!;
    public MessageBodyStatus Status { get; set; }

    /// <summary>The protected plain text when <see cref="Status"/> is <see cref="MessageBodyStatus.Saved"/>.</summary>
    public string? Body { get; set; }

    /// <summary>The provider's text was longer than Taylor OS keeps, so only its start is saved.</summary>
    public bool Truncated { get; set; }
    public DateTimeOffset ReadAtUtc { get; set; }
    public int Attempts { get; set; }
}

internal sealed class MessageBodyConfiguration : IEntityTypeConfiguration<MessageBodyRecord>
{
    public void Configure(EntityTypeBuilder<MessageBodyRecord> entity)
    {
        entity.ToTable("message_bodies");
        entity.HasKey(b => new { b.OwnerId, b.MailboxAlias, b.ProviderMessageId });
        entity.Property(b => b.MailboxAlias).HasMaxLength(64);
        entity.Property(b => b.ProviderMessageId).HasMaxLength(512).AsOrdinal();
        entity.Property(b => b.Status).HasConversion<string>().HasMaxLength(32);
        entity.HasOne<AccountConnection>().WithMany().HasForeignKey(b => new { b.OwnerId, b.MailboxAlias })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Plain text that keeps line breaks, without other control or format characters, bounded by code point.</summary>
internal static class MessageBodyText
{
    internal const int MaxLength = 100_000;

    public static string Clean(string? value, int maxLength, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        Span<char> encoded = stackalloc char[2];
        for (var index = 0; index < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out var consumed) != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
            }
            index += Math.Max(consumed, 1);
            if (rune.Value == '\r')
            {
                // A CRLF pair becomes one line break.
                if (index < value.Length && value[index] == '\n') continue;
                rune = new Rune('\n');
            }
            else if (rune.Value is not ('\n' or '\t') && (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format))
            {
                continue;
            }
            if (builder.Length + rune.Utf16SequenceLength > maxLength)
            {
                truncated = true;
                break;
            }
            builder.Append(encoded[..rune.EncodeToUtf16(encoded)]);
        }
        return builder.ToString().Trim();
    }
}
