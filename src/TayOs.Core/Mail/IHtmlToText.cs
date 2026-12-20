namespace TayOs.Mail;

/// <summary>Converts an HTML message body to plain text without loading external resources.</summary>
public interface IHtmlToText
{
    string Convert(string html);
}
