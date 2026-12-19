using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using Connector.Core;
using Connector.Core.Configuration;

namespace Connector.Engine;

/// <summary>
/// Envoi d'une facture par e-mail (PDF en pièce jointe) au destinataire tenu dans le référentiel.
/// Un envoi réussi n'est jamais rejoué (l'état « sent » est écrit par le flux) ; un échec réseau est repris au passage suivant.
/// </summary>
public sealed class SmtpInvoiceSender(MailConfig config) : IInvoiceSender
{
    public async Task SendAsync(InvoiceInfo invoice, InvoiceFile file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(invoice.RecipientEmail))
            throw new RejectedException($"facture {invoice.Number} : pas de destinataire");

        using var message = new MailMessage
        {
            From = string.IsNullOrWhiteSpace(config.FromName) ? new MailAddress(config.From) : new MailAddress(config.From, config.FromName),
            Subject = Fill(config.Subject, invoice),
            Body = Fill(config.Body, invoice),
            IsBodyHtml = false
        };
        message.To.Add(invoice.RecipientEmail);
        if (!string.IsNullOrWhiteSpace(config.Bcc)) message.Bcc.Add(config.Bcc);

        using var content = new MemoryStream(file.Content, writable: false);
        message.Attachments.Add(new Attachment(content, file.FileName, MediaTypeNames.Application.Pdf));

        using var smtp = new SmtpClient(config.Host, config.Port) { EnableSsl = config.UseSsl, Timeout = 60_000 };
        if (!string.IsNullOrWhiteSpace(config.User))
            smtp.Credentials = new NetworkCredential(Secret.Resolve(config.User), Secret.Resolve(config.Password));

        // SmtpClient n'accepte pas de jeton d'annulation : l'annulation est prise en compte avant l'envoi seulement.
        ct.ThrowIfCancellationRequested();
        await smtp.SendMailAsync(message, ct);
    }

    internal static string Fill(string template, InvoiceInfo invoice) => template
        .Replace("{invoice}", invoice.Number)
        .Replace("{customer}", invoice.CustomerName ?? invoice.CustomerNumber)
        .Replace("{date}", invoice.Date.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.GetCultureInfo("fr-FR")));
}
