#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Depix.PaymentHandlers;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Depix.Services;

public sealed class PixCheckoutService(
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    EventAggregator events,
    IOptions<DataDirectories> dataDirectories,
    IDataProtectionProvider protectionProvider,
    ILogger<PixCheckoutService> logger) : BackgroundService
{
    private readonly string journalDirectory = Path.Combine(dataDirectories.Value.DataDir, "depix-confirmed-deposits");
    private readonly IDataProtector protector = protectionProvider.CreateProtector("DePix.ConfirmedDeposits.v1");
    private readonly ConcurrentDictionary<string, ConfirmedDeposit> pending = new();

    internal async Task<bool> ConfirmAsync(string invoiceId, string destination, DePixPaymentMethodDetails details)
    {
        // Only retain the provider's confirmed payment instructions, never the payer document or credentials.
        var deposit = new ConfirmedDeposit(invoiceId, destination, details.QrId!, details.QrImageUrl,
            details.CopyPaste!, details.DepixAddress, details.ValueInCents);
        WriteJournal(deposit);
        deposit = pending.GetOrAdd(invoiceId, deposit);
        return await PersistConfirmedAsync(deposit, CancellationToken.None);
    }

    internal async Task<bool> TryRecoverAsync(string invoiceId)
    {
        if (!pending.TryGetValue(invoiceId, out var deposit))
        {
            deposit = ReadJournal(JournalPath(invoiceId));
            if (deposit is null)
                return false;
            deposit = pending.GetOrAdd(invoiceId, deposit);
        }
        return await PersistConfirmedAsync(deposit, CancellationToken.None);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            LoadJournal();
            foreach (var deposit in pending.Values)
            {
                stoppingToken.ThrowIfCancellationRequested();
                await PersistConfirmedAsync(deposit, stoppingToken);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task<bool> PersistConfirmedAsync(ConfirmedDeposit deposit, CancellationToken cancellationToken)
    {
        // Persist independently of PostgreSQL so an already-created QR survives a database outage or restart.
        // Retain a process-local copy as well in case the journal itself is temporarily unavailable.
        WriteJournal(deposit);
        try
        {
            if (!handlers.TryGetValue(DePixPlugin.PixPmid, out var paymentMethod) ||
                paymentMethod is not PixPaymentMethodHandler handler)
                return false;

            var details = new DePixPaymentMethodDetails
            {
                QrId = deposit.QrId,
                QrImageUrl = deposit.QrImageUrl,
                CopyPaste = deposit.CopyPaste,
                DepixAddress = deposit.DepixAddress,
                ValueInCents = deposit.ValueInCents
            };
            var (prompt, saved) = await UpdatePromptAsync(deposit.InvoiceId, handler, PixCheckoutState.DepositPending,
                _ => details, deposit.Destination, cancellationToken);
            if (saved is not null)
            {
                events.Publish(new InvoiceNewPaymentDetailsEvent(deposit.InvoiceId, saved, handler.PaymentMethodId));
                Forget(deposit);
                return true;
            }

            // Another recovery attempt may have committed the same result, including when a commit reply was lost.
            var committed = prompt?.Details is { } stored &&
                handler.ParsePaymentPromptDetails(stored) is DePixPaymentMethodDetails existing &&
                existing.CheckoutState is null && prompt.Destination == deposit.Destination &&
                existing.QrId == deposit.QrId && existing.CopyPaste == deposit.CopyPaste &&
                existing.ValueInCents == deposit.ValueInCents;
            if (!committed)
                logger.LogWarning("The invoice {InvoiceId} no longer has a matching pending Pix prompt for its confirmed deposit.", deposit.InvoiceId);
            // Do not overwrite another prompt or recreate an invoice that has been deleted.
            Forget(deposit);
            return committed;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Saving the confirmed Pix deposit for invoice {InvoiceId} will be retried. {ErrorType}",
                deposit.InvoiceId, ex.GetType().Name);
            return false;
        }
    }

    private string JournalPath(string invoiceId) => Path.Combine(journalDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(invoiceId))) + ".deposit");

    private void WriteJournal(ConfirmedDeposit deposit)
    {
        var path = JournalPath(deposit.InvoiceId);
        if (File.Exists(path))
            return;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(journalDirectory);
            var payload = Encoding.UTF8.GetBytes(protector.Protect(JsonSerializer.Serialize(deposit)));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A concurrent recovery attempt has already written the same confirmed result.
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not write the Pix recovery journal for invoice {InvoiceId}. {ErrorType}",
                deposit.InvoiceId, ex.GetType().Name);
        }
        finally
        {
            if (File.Exists(temporary))
                TryDeleteJournal(temporary);
        }
    }

    private ConfirmedDeposit? ReadJournal(string path)
    {
        try
        {
            var result = JsonSerializer.Deserialize<ConfirmedDeposit>(protector.Unprotect(File.ReadAllText(path)));
            if (result is null || string.IsNullOrEmpty(result.InvoiceId) || JournalPath(result.InvoiceId) != path ||
                string.IsNullOrEmpty(result.QrId) || string.IsNullOrEmpty(result.CopyPaste) || string.IsNullOrEmpty(result.Destination))
                throw new InvalidDataException("Invalid confirmed Pix deposit journal entry.");
            return result;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not read a Pix recovery journal entry. {ErrorType}", ex.GetType().Name);
            return null;
        }
    }

    private void LoadJournal()
    {
        if (!Directory.Exists(journalDirectory))
            return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(journalDirectory, "*.deposit"))
            {
                if (ReadJournal(path) is { } deposit)
                    pending.TryAdd(deposit.InvoiceId, deposit);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not enumerate Pix recovery journal entries. {ErrorType}", ex.GetType().Name);
        }
    }

    private void Forget(ConfirmedDeposit deposit)
    {
        pending.TryRemove(deposit.InvoiceId, out _);
        TryDeleteJournal(JournalPath(deposit.InvoiceId));
    }

    private void TryDeleteJournal(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not delete a Pix recovery journal entry. {ErrorType}", ex.GetType().Name);
        }
    }

    internal static bool IsOpenForPayment(InvoiceEntity invoice) =>
        !invoice.Archived && invoice.Status == InvoiceStatus.New && !invoice.IsExpired();

    internal async Task<(PaymentPrompt? Prompt, DePixPaymentMethodDetails? Updated)> UpdatePromptAsync(
        string invoiceId, PixPaymentMethodHandler handler, PixCheckoutState expectedState,
        Func<DePixPaymentMethodDetails, DePixPaymentMethodDetails> updateDetails, string? destination = null,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            await using var db = invoiceRepository.DbContextFactory.CreateContext();
            var row = await db.Invoices.Include(i => i.Payments).SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
            if (row is null)
                return (null, null);

            var invoice = row.GetBlob();
            var prompt = invoice.GetPaymentPrompt(handler.PaymentMethodId);
            if (prompt is not { Activated: true, Details: not null } || (expectedState == PixCheckoutState.PayerIdentificationRequired &&
                (!IsOpenForPayment(invoice) || prompt.Calculate().Due <= 0)))
                return (null, null);

            var current = handler.ParsePaymentPromptDetails(prompt.Details) as DePixPaymentMethodDetails;
            if (current?.CheckoutState != expectedState)
                return (prompt, null);

            var details = updateDetails(current);
            prompt.Destination = destination;
            prompt.Details = JToken.FromObject(details, handler.Serializer);
            invoice.SetPaymentPrompt(handler.PaymentMethodId, prompt);
            row.SetBlob(invoice);
            if (destination is not null)
                InvoiceRepository.AddToTextSearch(db, row, destination);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return (prompt, details);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Re-read the invoice after another writer changed its row version before making the transition.
            }
        }
    }

    private sealed record ConfirmedDeposit(string InvoiceId, string Destination, string QrId, string? QrImageUrl,
        string CopyPaste, string? DepixAddress, int? ValueInCents);
}
