#nullable enable

using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Lightning;
using BTCPayServer.Models;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Services.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NBitcoin;
using NBitcoin.DataEncoders;
using System.Net.Http;
using System.Text.Json;

public static class PhoenixdReflectionHelper
{
    public static object? GetPhoenixdClientInstance()
    {
        var lightningAssembly = AppDomain.CurrentDomain
            .GetAssemblies()
            .FirstOrDefault(a => {
                var name = a.GetName()?.Name;
                return name != null && name.Contains("BTCPayServer.Lightning.Phoenixd");
        });
        if (lightningAssembly == null)
            return null;

        var phoenixdLightningClientType = lightningAssembly.GetType("BTCPayServer.Lightning.Phoenixd.PhoenixdLightningClient");
        if (phoenixdLightningClientType == null)
            return null;

        var instanceProp = phoenixdLightningClientType.GetProperty("PhoenixdClientInstance",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
        if (instanceProp == null)
            return null;

        return instanceProp.GetValue(null);
    }
}

namespace BTCPayServer.Lightning.Phoenixd.ViewComponents
{
    public class PhoenixdNavItemViewComponent : ViewComponent
    {
        public Task<IViewComponentResult> InvokeAsync()
        {
            bool isInitialized = PhoenixdReflectionHelper.GetPhoenixdClientInstance() != null;
            return Task.FromResult((IViewComponentResult)View(isInitialized));
        }
    }
}

namespace BTCPayServer.Lightning.Phoenixd.Controllers
{
    public class LightningPaymentViewModel
    {
        [Required]
        public string BitcoinAddress { get; set; } = string.Empty;

        [Required]
        public long Amount { get; set; }

        [Required]
        public long Feerate { get; set; }

        public long LightningBalance { get; set; }
        public long LightningFeeCredit { get; set; }
    }

    [Route("~/plugins/phoenixd")]
    public class PhoenixdController : Controller
    {
        private readonly dynamic _phoenixdClient;
        private static readonly HttpClient _httpClient = new HttpClient();

        private async Task<LightningPaymentViewModel> UpdateBalance(LightningPaymentViewModel model)
        {
            try
            {
                var balance = await _phoenixdClient.GetBalance();
                model.LightningBalance = balance.balanceSat;
                model.LightningFeeCredit = balance.feeCreditSat;
            }
            catch (Exception)
            {
                model.LightningBalance = 0;
                model.LightningFeeCredit = 0;
            }
            return model;
        }

        public PhoenixdController()
        {
            _phoenixdClient = PhoenixdReflectionHelper.GetPhoenixdClientInstance() ?? throw new Exception("Uninitialized PhoenixdClient");
        }

        [HttpGet("send")]
        public async Task<IActionResult> Send()
        {
            return View(await UpdateBalance(new LightningPaymentViewModel()));
        }

        [HttpPost("send")]
        public async Task<IActionResult> Send(LightningPaymentViewModel model)
        {
            if (!ModelState.IsValid)
                return View(await UpdateBalance(model));

            try
            {
                string destination = model.BitcoinAddress.Trim();

                // If user entered a Lightning Address (user@domain), resolve it to a BOLT11 invoice (LNURL-pay / Lightning Address)
                if (destination.Contains('@') && !destination.StartsWith("ln", StringComparison.OrdinalIgnoreCase))
                {
                    string invoice = await ResolveInvoiceFromLightningAddress(destination, model.Amount);
                    // SendPayment is expected to accept a BOLT11 invoice as the destination. We still pass amount and feerate
                    string transactionId = await _phoenixdClient.SendPayment(invoice, model.Amount, model.Feerate);
                    if (Regex.IsMatch(transactionId, @"^[0-9a-fA-F]{64}$"))
                    {
                        TempData["SuccessMessage"] = $"Successful Lightning payment to <strong>{destination}</strong> with txid=<strong>{transactionId}</strong>";
                    }
                    else
                    {
                        throw new Exception(transactionId);
                    }
                }
                else
                {
                    // Default: assume on-chain address or invoice directly provided
                    string TransactionId = await _phoenixdClient.SendPayment(destination, model.Amount, model.Feerate);
                    if (Regex.IsMatch(TransactionId, @"^[0-9a-fA-F]{64}$"))
                    {
                        TempData["SuccessMessage"] = $"Successful payment to <strong>{destination}</strong> with txid=<strong>{TransactionId}</strong>";
                    }
                    else
                    {
                        throw new Exception(TransactionId);
                    }
                }
            }
            catch (Exception ex)
            {
                ModelState.AddModelError(string.Empty, $"Error: {ex.Message}");
                return View(await UpdateBalance(model));
            }

            return RedirectToAction(nameof(Send));
        }

        /// <summary>
        /// Resolve a Lightning Address (user@domain) into a BOLT11 invoice using LNURL-pay/.well-known/lnurlp.
        /// Amount passed in is in satoshis. LNURL expects msat.
        /// </summary>
        private async Task<string> ResolveInvoiceFromLightningAddress(string lightningAddress, long amountSat)
        {
            // Validate basic form
            var parts = lightningAddress.Split('@');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                throw new Exception("Invalid Lightning Address format. Expected user@domain.");

            var user = parts[0];
            var domain = parts[1];

            // LNURL-pay expects amount in msat
            long amountMsat;
            try
            {
                checked { amountMsat = checked(amountSat * 1000L); }
            }
            catch (OverflowException)
            {
                throw new Exception("Amount is too large.");
            }

            // First try well-known path: https://domain/.well-known/lnurlp/user
            // Some providers accept an "amount" query parameter already on this endpoint
            var wellKnownUrl = $"https://{domain}/.well-known/lnurlp/{Uri.EscapeDataString(user)}";
            HttpResponseMessage resp;

            resp = await _httpClient.GetAsync($"{wellKnownUrl}?amount={amountMsat}");
            if (!resp.IsSuccessStatusCode)
            {
                resp = await _httpClient.GetAsync(wellKnownUrl);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception($"Could not fetch Lightning Address metadata from {wellKnownUrl} (status {(int)resp.StatusCode}).");
            }

            using var stream = await resp.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            // If the endpoint returned an error object with "status":"ERROR", respect it
            if (root.TryGetProperty("status", out var statusElem) &&
                statusElem.ValueKind == JsonValueKind.String &&
                statusElem.GetString()?.Equals("ERROR", StringComparison.OrdinalIgnoreCase) == true)
            {
                var reason = root.TryGetProperty("reason", out var reasonElem) ? reasonElem.GetString() : "Unknown error";
                throw new Exception($"Lightning Address lookup failed: {reason}");
            }

            // The object must contain a callback URL for creating invoices
            string? callback = null;
            if (root.TryGetProperty("callback", out var callbackElem) && callbackElem.ValueKind == JsonValueKind.String)
            {
                callback = callbackElem.GetString();
            }
            else if (root.TryGetProperty("payjoin_endpoint", out var altElem) && altElem.ValueKind == JsonValueKind.String)
            {
                // Not standard, but just in case - prefer callback, otherwise fail
                callback = altElem.GetString();
            }

            if (string.IsNullOrWhiteSpace(callback))
                throw new Exception("Lightning Address metadata did not provide a callback to create an invoice.");

            // Build callback URL with amount (msat). The callback may already contain query parameters.
            var delim = callback.Contains("?") ? "&" : "?";
            var callbackWithAmount = $"{callback}{delim}amount={amountMsat}";

            // Some servers may require additional parameters (like 'comment'); we keep it minimal
            var cbResp = await _httpClient.GetAsync(callbackWithAmount);
            if (!cbResp.IsSuccessStatusCode)
                throw new Exception($"Invoice callback failed with status {(int)cbResp.StatusCode}.");

            using var cbStream = await cbResp.Content.ReadAsStreamAsync();
            using var cbDoc = await JsonDocument.ParseAsync(cbStream);
            var cbRoot = cbDoc.RootElement;

            if (cbRoot.TryGetProperty("status", out var cbStatus) &&
                cbStatus.ValueKind == JsonValueKind.String &&
                cbStatus.GetString()?.Equals("ERROR", StringComparison.OrdinalIgnoreCase) == true)
            {
                var reason = cbRoot.TryGetProperty("reason", out var reasonElem) ? reasonElem.GetString() : "Unknown error";
                throw new Exception($"Invoice generation failed: {reason}");
            }

            // Invoice may be in "pr" property (standard), or sometimes "invoice"
            string? invoice = null;
            if (cbRoot.TryGetProperty("pr", out var prElem) && prElem.ValueKind == JsonValueKind.String)
            {
                invoice = prElem.GetString();
            }
            else if (cbRoot.TryGetProperty("invoice", out var invElem) && invElem.ValueKind == JsonValueKind.String)
            {
                invoice = invElem.GetString();
            }

            if (string.IsNullOrWhiteSpace(invoice))
                throw new Exception("Invoice not found in the response from the Lightning Address provider.");

            return invoice;
        }
    }
}
