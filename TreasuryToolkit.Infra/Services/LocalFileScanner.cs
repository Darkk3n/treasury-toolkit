using System.Reflection;
using System.Text.RegularExpressions;
using iText.IO.Util;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Filter;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using TreasuryToolkit.Core.Contracts;
using TreasuryToolkit.Core.Models;
using TreasuryToolkit.Core.Text;
using Rectangle = iText.Kernel.Geom.Rectangle;

namespace TreasuryToolkit.Infra.Services
{
    public class LocalFileScanner : IFileScanner
    {
        static LocalFileScanner()
        {
            // Some receipts use CJK CID fonts (e.g. STSong-Light / UniGB-UCS2-H), whose CMaps live in the
            // itext.font_asian package. iText looks for that assembly by scanning the app folder for DLLs or
            // through the deps context, and neither works in the single-file release exe, so text extraction
            // fails with "The CMap ... was not found". Loading it by name and registering it fixes the lookup.
            try
            {
                ResourceUtil.AddToResourceSearch(Assembly.Load("itext.font_asian"));
            }
            catch (Exception)
            {
                // Package missing: only receipts with those fonts fail, with iText's own error in the grid.
            }
        }

        public void ScanPdfFiles(string[] files, Action<string> onProgress, Action<ScannedPaymentData> onRowExtracted)
        {
            for (int i = 0; i < files.Length; i++)
            {
                string filePath = files[i];
                string fileNameOnly = Path.GetFileName(filePath);
                int fileHumanIndex = i + 1;

                onProgress?.Invoke($"Procesando Archivo {fileHumanIndex} de {files.Length}: {fileNameOnly}...");

                try
                {
                    using PdfReader pdfReader = new(filePath);
                    using PdfDocument pdfDoc = new(pdfReader);
                    int totalPages = pdfDoc.GetNumberOfPages();

                    // Rows are held back one page so a following continuation page can be folded into them.
                    ScannedPaymentData pendingRow = null;

                    // Read from page 1 only and copied onto every row of the file
                    string clientName = null;

                    for (int pageNum = 1; pageNum <= totalPages; pageNum++)
                    {
                        if (totalPages > 1)
                        {
                            onProgress?.Invoke($"Procesando {fileNameOnly} (Página {pageNum}/{totalPages})...");
                        }

                        PdfPage page = pdfDoc.GetPage(pageNum);
                        string pageText = PdfTextExtractor.GetTextFromPage(page);

                        // Incoming-transfer details print the issuer's name across two columns, which the
                        // plain extraction interleaves line by line: read each half of the page on its own
                        if (IsIncomingTransferDetail(pageText))
                        {
                            pageText = ColumnOrderedText(page);
                        }

                        if (pageNum == 1)
                        {
                            clientName = ExtractClientName(pageText);
                        }

                        string amount = string.Empty, vendor = string.Empty, concept = string.Empty, currency = string.Empty, date = string.Empty;
                        if (!string.IsNullOrWhiteSpace(pageText))
                        {
                            ExtractPdfDataPoints(pageText, out amount, out vendor, out concept, out currency, out date);
                        }

                        bool pageHasNoData = string.IsNullOrWhiteSpace(amount)
                            && string.IsNullOrWhiteSpace(vendor)
                            && string.IsNullOrWhiteSpace(concept)
                            && string.IsNullOrWhiteSpace(currency)
                            && string.IsNullOrWhiteSpace(date);

                        // CONTINUATION PAGE: nothing to extract, right after a page of the same file that
                        // did yield data (e.g. an interbank transfer receipt whose "Detalle de firmas" table spills
                        // onto page 2). It belongs to that receipt, so extend its row instead of creating a
                        // new one — the processor then keeps both pages together in a single output PDF.
                        // A page with no data that does NOT follow a recognized page (unknown layout) still
                        // gets its own empty row so the user can fill it in manually.
                        if (pageHasNoData && pendingRow != null && RowHasData(pendingRow))
                        {
                            pendingRow.PageCount++;
                            continue;
                        }

                        if (pendingRow != null) onRowExtracted?.Invoke(pendingRow);

                        pendingRow = new ScannedPaymentData
                        {
                            Date = date,
                            FileName = fileNameOnly,
                            Vendor = vendor,
                            Concept = concept,
                            Amount = amount,
                            Currency = currency,
                            ClientName = clientName
                        };
                    }

                    if (pendingRow != null) onRowExtracted?.Invoke(pendingRow);
                }
                catch (Exception ex)
                {
                    // 🚀 Fallback error payload to show in the UI grid
                    onRowExtracted?.Invoke(new ScannedPaymentData
                    {
                        Date = DateTime.Now.ToString("yyyyMMdd"),
                        FileName = fileNameOnly,
                        Vendor = "ERROR",
                        Concept = "Failed to parse file",
                        Amount = ex.Message,
                        Currency = ""
                    });
                }
            }
        }

        /// <summary>
        /// Cuts a raw vendor string at the first adjacent field label or legal-entity suffix
        /// (SA DE CV, S DE RL DE CV, SAPI DE CV, SC...), keeping only the company's core name.
        /// </summary>
        internal static string StripCompanySuffix(string rawVendorName) =>
            Regex.Split(rawVendorName,
                @"(?:RFC|Banco|Monto|Importe|Motivo|Concepto|Dato\s*no\s*verificado" +
                @"|\bMEXICOS\s*DERL\b" +                 // Explicitly targets a known problem string
                @"|\bS\s*DE?\s*R?L?\s*DE?\s*C?V?\b" +    // Dynamic catcher for S DE RL DE CV fragments
                @"|\bSA\s*DE\s*C?V?\b" +                 // Dynamic catcher for SA DE CV fragments
                @"|\bSAB\b(?=\s*(?:DE\b|$))" +           // SAB DE CV (sociedad anónima bursátil)
                @"|\bS\s*A\b(?=\s*(?:DE?\b|$))" +        // "SA"/"S A" cut off by a line wrap ("... SA", "... S A DE", "... SA D")
                @"|\s[SA]\s*$" +                         // lone "S"/"A" left by a cut-off "S.A."/"S.C."/"A.C."
                @"|\bSAPI\s*DE\s*C?V?\b" +               // Dynamic catcher for SAPI DE CV fragments
                @"|\bS\s*DE?R?L?\b" +                    // Catches "S DERL" or "S DE RL"
                @"|\bSC\b)",                             // Isolated SC boundary
                RegexOptions.IgnoreCase)[0];

        /// <summary>
        /// The account holder the receipt was issued to, with whitespace collapsed, or null when none is found:
        /// <list type="number">
        /// <item>"Nombre del Cliente:" (top of the page), value on the label's line.</item>
        /// <item>"Nombre del Ordenante:" (middle of the page, under the charge details), value on the label's
        /// line, or else on the line right above it: in some layouts the name is vertically centered next to
        /// the label and the text extractor emits it first, e.g.
        /// <c>EMPRESA DEMO SA DE CV</c> / <c>Nombre del Ordenante:</c>.</item>
        /// <item>"Contrato:" at the start of a line (top of the page), value on the label's line with the
        /// trailing contract number dropped, e.g. <c>Contrato:  EMPRESA DEMO SA DE CV 000012345678</c>.</item>
        /// <item>No label (frequent-operation transfers printed from the browser): the line above a date-only
        /// line that is followed by "Resultado de transferencia", e.g.
        /// <c>EMPRESA DEMO SA DE CV</c> / <c>15/01/2026</c> / <c>Resultado de transferencia</c>.</item>
        /// <item>Incoming-transfer details (<see cref="IsIncomingTransferDetail"/>, column-ordered text): the
        /// receiving account's "Nombre de cuenta", value on the label's line or the line below it.</item>
        /// </list>
        /// </summary>
        internal static string ExtractClientName(string pageText)
        {
            if (string.IsNullOrWhiteSpace(pageText)) return null;

            if (IsIncomingTransferDetail(pageText))
            {
                Match accountNameMatch = Regex.Match(pageText, @"^[ \t]*Nombre\s+de\s+cuenta[ \t]*(?:\r?\n[ \t]*)?([^\r\n]+)",
                    RegexOptions.IgnoreCase | RegexOptions.Multiline);
                return accountNameMatch.Success ? CollapseWhitespace(accountNameMatch.Groups[1].Value) : null;
            }

            Match clientMatch = Regex.Match(pageText, @"Nombre\s+del\s+Cliente:[ \t]*([^\r\n]+)", RegexOptions.IgnoreCase);
            if (clientMatch.Success)
            {
                return CollapseWhitespace(clientMatch.Groups[1].Value);
            }

            Match ordererInlineMatch = Regex.Match(pageText, @"Nombre\s+del\s+Ordenante:[ \t]*([^\r\n]+)", RegexOptions.IgnoreCase);
            if (ordererInlineMatch.Success)
            {
                return CollapseWhitespace(ordererInlineMatch.Groups[1].Value);
            }

            // Label alone on its line: the name is the line above, unless that line is another "Label: value" field
            Match ordererAboveMatch = Regex.Match(pageText, @"([^\r\n]+)\r?\n[ \t]*Nombre\s+del\s+Ordenante:[ \t]*(?:\r?\n|$)", RegexOptions.IgnoreCase);
            if (ordererAboveMatch.Success && !ordererAboveMatch.Groups[1].Value.Contains(':'))
            {
                return CollapseWhitespace(ordererAboveMatch.Groups[1].Value);
            }

            // Only at the start of a line: other layouts carry a bare "... Contrato: 00000001" mid-line
            Match contractMatch = Regex.Match(pageText, @"^[ \t]*Contrato:[ \t]*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (contractMatch.Success)
            {
                // The contract number follows the name
                return CollapseWhitespace(Regex.Replace(contractMatch.Groups[1].Value, @"(?:^|\s+)\d{4,}\s*$", ""));
            }

            // Frequent-operation transfers printed from the browser: no label at all, the name is the line right
            // above the date line that heads "Resultado de transferencia"
            Match resultHeaderMatch = Regex.Match(pageText,
                @"^[ \t]*([^\r\n:]+?)[ \t]*\r?\n[ \t]*\d{1,2}/\d{1,2}/\d{4}[ \t]*\r?\n[ \t]*Resultado\s+de\s+transferencia",
                RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (resultHeaderMatch.Success)
            {
                return CollapseWhitespace(resultHeaderMatch.Groups[1].Value);
            }

            return null;
        }

        private static string CollapseWhitespace(string text)
        {
            string collapsed = Regex.Replace(text, @"\s+", " ").Trim();
            return collapsed.Length == 0 ? null : collapsed;
        }

        private static bool RowHasData(PaymentRowData row) =>
            !string.IsNullOrWhiteSpace(row.Amount)
            || !string.IsNullOrWhiteSpace(row.Vendor)
            || !string.IsNullOrWhiteSpace(row.Concept)
            || !string.IsNullOrWhiteSpace(row.Currency)
            || !string.IsNullOrWhiteSpace(row.Date);

        internal static string CleanseAndHealText(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return string.Empty;

            // 1. Replace any literal tabs, carriage returns, or newlines with a single space
            string cleaned = Regex.Replace(rawText, @"[\r\n\t]+", " ");

            // 2. Fix inner-word splitting issues (e.g., " SERVICI OS" or "QUERETA RO")
            // This looks for an isolated trailing part of a word and welds it back to its core.
            // Short Spanish words ("REEMBOLSO DE GASTOS", "DISENO EN", "PROVEEDOR Y ASOCIADOS", "COMERCIAL E
            // INDUSTRIAL") are not word fragments, so they are left alone: neither welded onto the word before
            // them nor taking the next fragment ("... MEXICO Y C" stays as is).
            const string shortWords = "(?:DE|EN|LA|EL|AL|Y|E)";

            // 2a. A fragment followed by a single letter is one word split in two ("NE W" → "NEW",
            // "D E" → "DE"), so they are joined to each other rather than the fragment to the word before it
            cleaned = Regex.Replace(cleaned, $@"\b(?!{shortWords}\s)([A-Za-z]{{1,2}})\s(?!Y\b)([A-Za-z])\b", "$1$2", RegexOptions.IgnoreCase);

            cleaned = Regex.Replace(cleaned, $@"\b(?!{shortWords}\s)([A-Za-z]+)\s(?!{shortWords}\b)([A-Za-z]{{1,2}}\b)", "$1$2", RegexOptions.IgnoreCase);

            // 3. Fix words split by massive gaps (e.g., "LOGISTI   CO")
            cleaned = Regex.Replace(cleaned, @"([A-Za-z]+)\s{2,}([A-Za-z]+)", "$1$2");

            // 4. Collapse any remaining multi-spaces down to a single standard space and trim edges
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();

            return cleaned;
        }

        internal static void ExtractPdfDataPoints(string rawPdfText, out string amount, out string vendorName, out string reason, out string currency, out string date)
        {
            amount = string.Empty;
            vendorName = string.Empty;
            reason = string.Empty;
            currency = string.Empty;
            date = string.Empty;

            // Its labels carry no colon and appear in no other layout, so it is read by its own rules alone
            if (IsIncomingTransferDetail(rawPdfText))
            {
                ExtractIncomingTransferDataPoints(rawPdfText, out amount, out vendorName, out currency, out date);
                return;
            }

            // --- 1. REAL AMOUNT EXTRACTION (Importe) ---
            // This pattern captures "Importe:", any spaces, and numbers formatted like 12,345.00
            // The \. ensures it looks for a literal period right before the cents
            #region Amount
            // "Importe Divisa:" is the amount in foreign-currency transfers (next to "Importe USD:" / "Importe Cargo:")
            string amountPattern = @"(?:Importe(?:\s+a\s+enviar|\s+de\s+la\s+operaci[ó]n|\s+Divisa)?|Monto):\s*(?:\$\s*)?([0-9]{1,3}(?:,[0-9]{3})*\.[0-9]{2}|[0-9]+\.[0-9]{2})";

            Match amountMatch = Regex.Match(rawPdfText, amountPattern, RegexOptions.IgnoreCase);
            if (amountMatch.Success)
            {
                amount = amountMatch.Groups[1].Value; // Captures "12,345.00"
            }
            #endregion

            // 2. REASON EXTRACTION (The Confident Greedy Fix)
            // Changing +? to + forces it to grab the whole phrase on that line.
            // The lookahead ensures that if "Referencia" is present, it stops right before it.
            #region Reason
            Match reasonMatch = Regex.Match(
                rawPdfText,
                @"(?<!\bdel\s)(?:Motivo(?:\s+de\s+pago)?|Concepto(?:\s+de\s+pago)?|Concepto\s+CIE|Detalle\s+de\s+pago|Referencia\s+del\s+Beneficiario):\s*([^\r\n]+)",
                RegexOptions.IgnoreCase);

            if (reasonMatch.Success)
            {
                string rawReason = reasonMatch.Groups[1].Value;

                // Step 2: Drop the blade if the word "Referencia" exists on that line, 
                // throwing away the reference numbers and keeping only the reason text.
                string cleanReason = Regex.Split(rawReason, @"Referencia", RegexOptions.IgnoreCase)[0];

                // A long reason wraps onto the next line(s) ("INSCRIPCION CUARTO DE" / "PRIMARIA"). Skipped when a
                // "Referencia:" value shares the line, since the wrapped text could then be either column's.
                if (!Regex.IsMatch(rawReason, @"Referencia[^:]*:\s*\S", RegexOptions.IgnoreCase))
                {
                    int reasonLineEnd = reasonMatch.Groups[1].Index + reasonMatch.Groups[1].Length;
                    // Trimmed first: a wide gap left before "Referencia" would be read as a word split by the healer
                    cleanReason = cleanReason.TrimEnd() + " " + string.Join(" ", WrappedReasonLinesAfter(rawPdfText, reasonLineEnd + 1));
                }

                // Step 3: Run it through the healer to fix spacing or layout bugs
                reason = CleanseAndHealText(cleanReason);
            }
            #endregion

            // 3. VENDOR NAME EXTRACTION (Tuned with STOP boundary and fallback)
            // Captures everything after the label but STOPS looking if it hits numbers, colons, or "Dato no verificado"
            #region Vendor
            string structuralPattern = @"(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):.*?(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s:beneficiario):\s*([^\r\n:]+)";

            // TWO-COLUMN, VERTICALLY-CENTERED LAYOUT (interbank transfer receipts)
            // Both "Titular de la cuenta:" labels share one line and each name wraps around it, so the
            // text extractor interleaves the two columns line by line, e.g.:
            //     EMPRESA DEMO MEXICO I                                           <- ordering, line 1
            //     PROVEEDOR EJEMPLO SA                                            <- beneficiary, line 1
            //     Titular de la cuenta: NDUSTRIAL SERVICIO S Titular de la cuenta:
            //     DE CV                                                           <- beneficiary, line 2
            //     DE RL DE CV                                                     <- ordering, line 3
            // The 2nd label ends its line, so the generic pattern would grab "DE CV" from the next
            // line. Here the beneficiary is the line right above the label line plus the line right below.
            Match centeredColumnsMatch = Regex.Match(
                rawPdfText,
                @"([^\r\n]+)\r?\n[^\r\n]*(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):[^\r\n]*(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):[ \t]*\r?\n([^\r\n]+)",
                RegexOptions.IgnoreCase);

            Match structuralMatch = Regex.Match(rawPdfText, structuralPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (centeredColumnsMatch.Success)
            {
                string rawVendorName = $"{centeredColumnsMatch.Groups[1].Value} {centeredColumnsMatch.Groups[2].Value}";
                vendorName = CleanseAndHealText(StripCompanySuffix(rawVendorName));
            }
            else if (structuralMatch.Success)
            {
                string rawVendorName = structuralMatch.Groups[1].Value + WrappedPayeeNameRemainder(rawPdfText, structuralMatch);

                vendorName = CleanTwoColumnPayeeName(rawVendorName);
            }
            else
            {
                // "Cuenta Abono:" or, in foreign-currency transfers, "Cuenta de" wrapped onto the line above "Abono:"
                string cuentaAbonoPattern = @"Cuenta\s+(?:de\s+)?Abono:\s*(?:[\d\s-]+\s+)?(?:-\s+)?([A-ZÁÉÍÓÚÑ\s]+)";
                Match cuentaAbonoMatch = Regex.Match(rawPdfText, cuentaAbonoPattern, RegexOptions.IgnoreCase);

                if (cuentaAbonoMatch.Success)
                {
                    vendorName = CleanVendorName(cuentaAbonoMatch.Groups[1].Value.Trim());
                }
                else
                {
                    // Fallback: Single match structural processing. "Nombre del tercero:" is the payee in
                    // frequent-operation transfer receipts printed from the browser.
                    string fallbackPattern = @"(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario|Nombre\s+del\s+tercero):\s*([^\r\n:]+)";
                    Match fallbackMatch = Regex.Match(rawPdfText, fallbackPattern, RegexOptions.IgnoreCase);

                    if (fallbackMatch.Success)
                    {
                        vendorName = CleanseAndHealText(StripCompanySuffix(fallbackMatch.Groups[1].Value));
                    }
                }
            }

            // 3b. UNVERIFIED-LABEL FALLBACK
            // Some receipts print "Nombre del beneficiario: Dato no verificado por esta institución"
            // with no name after the label at all — the real payee name instead sits on its own line
            // above the label's line (the label itself is often preceded on that line by other text,
            // e.g. "Asunto beneficiario: 000000000000000000 Nombre del beneficiario: ..."). Only kicks
            // in when nothing above found a name. A long name wraps, and its earlier lines come above that one:
            //     Descripción del banco: BANCO DEMO Clave banco: 00001
            //     PROVEEDOR EJEMPLO CENTRO SA DE                   <- name, line 1
            //     CV                                               <- name, line 2
            //     Asunto beneficiario: 000000000000000002 Nombre del beneficiario:
            //     Dato no verificado por esta
            // so label-free lines are joined upwards until a "Label: value" line or a "Datos ..." section header.
            if (string.IsNullOrWhiteSpace(vendorName))
            {
                Match precedingLineMatch = Regex.Match(
                    rawPdfText,
                    @"((?:^[^\r\n:]+\r?\n)*?)([^\r\n]+)\r?\n[^\r\n]*(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):\s*Dato\s*no\s*verificado",
                    RegexOptions.IgnoreCase | RegexOptions.Multiline);

                if (precedingLineMatch.Success)
                {
                    string rawVendorName = precedingLineMatch.Groups[2].Value;
                    if (!rawVendorName.Contains(':'))
                    {
                        string[] wrappedLines = precedingLineMatch.Groups[1].Value
                            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                        // Keep only the run right above the name's last line, below any section header
                        int start = Array.FindLastIndex(wrappedLines, l => Regex.IsMatch(l, @"^\s*Datos\b", RegexOptions.IgnoreCase)) + 1;
                        rawVendorName = string.Join(" ", wrappedLines.Skip(start).Append(rawVendorName));
                    }
                    vendorName = CleanseAndHealText(StripCompanySuffix(rawVendorName));
                }
            }
            #endregion

            // --- 4. CURRENCY EXTRACTION (The Grand Finale) ---
            // Structural Sweep: Skip the 1st "Divisa", capture everything on the line of the 2nd "Divisa"
            #region Currency
            string currencyPattern = @"(?:Divisa(?:\s+de\s+la\s+cuenta)?|Moneda):.*?(?:Divisa(?:\s+de\s+la\s+cuenta)?|Moneda):\s*([^\r\n:]+)";
            Match currencyMatch = Regex.Match(rawPdfText, currencyPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);

            // Foreign-currency transfers: "Divisa Abono: USD" is the payment's currency. Checked first because
            // the only other "Divisa:" on that page is "Importe Divisa:", which carries the amount.
            Match creditCurrencyMatch = Regex.Match(rawPdfText, @"Divisa\s+Abono:[ \t]*([A-Za-z]{3})\b", RegexOptions.IgnoreCase);

            if (creditCurrencyMatch.Success)
            {
                currency = creditCurrencyMatch.Groups[1].Value.ToUpperInvariant();
                if (currency == "MXP") { currency = "MXN"; }
            }
            else if (currencyMatch.Success)
            {
                string rawCurrency = currencyMatch.Groups[1].Value;

                // Chop off any adjacent headers if the layout merges text lines
                string cleanCurrency = Regex.Split(rawCurrency, @"(?:Importe|Titular|RFC|Banco|Motivo|$)", RegexOptions.IgnoreCase)[0];

                currency = CleanseAndHealText(cleanCurrency); // Will return "MXN", "USD", etc.
                if (currency == "MXP") { currency = "MXN"; }
            }
            else
            {
                Match specialCurrencyMatch = Regex.Match(rawPdfText, @"Importe\s+a\s+enviar:\s*[0-9.,]+\s+([A-Za-z]+)", RegexOptions.IgnoreCase);
                if (specialCurrencyMatch.Success)
                {
                    currency = CleanseAndHealText(specialCurrencyMatch.Groups[1].Value);
                    if (currency == "MXP") { currency = "MXN"; }
                }
                // Fallback: If a PDF layout only has one single Currency label on the whole page
                else
                {
                    Match singleCurrencyMatch = Regex.Match(rawPdfText, @"(?:Divisa(?:\s+de\s+la\s+cuenta)?|Moneda):\s*([^\r\n:]+)", RegexOptions.IgnoreCase);
                    if (singleCurrencyMatch.Success)
                    {
                        string singleCurrency = Regex.Split(singleCurrencyMatch.Groups[1].Value, @"(?:Importe|Titular|RFC|Banco|Motivo|$)", RegexOptions.IgnoreCase)[0];
                        currency = CleanseAndHealText(singleCurrency);
                        if (currency == "MXP") { currency = "MXN"; }
                    }
                }
            }

            // 4b. SPID-SERVICE USD FALLBACK
            // Some receipts carry no Divisa/Moneda field at all, but a "Descripción del servicio: SPID"
            // tag marks the transfer as a USD-denominated SPID (US Dollar clearing) payment.
            // Last-resort check — only runs when every strategy above found nothing.
            if (string.IsNullOrWhiteSpace(currency))
            {
                Match spidServiceMatch = Regex.Match(
                    rawPdfText,
                    @"Descripci[oó]n\s+del\s+servicio:\s*SPID\b",
                    RegexOptions.IgnoreCase);

                if (spidServiceMatch.Success)
                {
                    currency = "USD";
                }
            }
            #endregion

            // --- 4. DATE EXTRACTION ---
            #region Date
            string lineWrappedDatePattern = @"(?:Fecha\s+y\s+hora\s+de\s+Liquidac(?:ió|i)n|Fecha\s+aplicac(?:ió|i)n):\s*([0-9]{1,2}[\/\-][0-9]{1,2}[\/\-][0-9]{2,4}|[0-9]{1,2}\s+de\s+[A-Za-záéíóúÁÉÍÓÚ]+\s+de\s+[0-9]{4}|[0-9]{1,2}[\/\-][A-Za-z]{3}[\/\-][0-9]{2,4})";

            Match lineWrappedMatch = Regex.Match(rawPdfText, lineWrappedDatePattern, RegexOptions.IgnoreCase);
            if (lineWrappedMatch.Success)
            {
                string extractedDate = lineWrappedMatch.Groups[1].Value;             
                DateTime parsedDate = DateTime.ParseExact(extractedDate, "dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
                date = parsedDate.ToString("yyyyMMdd");
            }
            else
            {
                var datePattern = @"(?:Fecha\s+de\s+(?:aplicación|liquidación|operación):?)\s*(?<date>\d{2}/\d{2}/\d{4})"
                    + @"|(?:Fecha\s+de)\s+(?<date>\d{2}/\d{2}/\d{4})[^\r\n]*[\r\n]+\s*liquidación:";

                Match dateMatch = Regex.Match(rawPdfText, datePattern, RegexOptions.IgnoreCase);
                if (dateMatch.Success)
                {
                    var rawDate = dateMatch.Groups[1].Value;
                    DateTime parsedDate = DateTime.ParseExact(rawDate, "dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
                    date = parsedDate.ToString("yyyyMMdd");
                }
            }
            #endregion
        }

        #region Incoming transfer detail
        /// <summary>
        /// "Detalles de la transacción" of a transfer received into the client's account: labels carry no colon
        /// ("Moneda del pago MXN") and the payer is the "Nombre del emisor". No other layout has these two labels.
        /// </summary>
        internal static bool IsIncomingTransferDetail(string pageText) =>
            Regex.IsMatch(pageText, @"Nombre\s+del\s+emisor", RegexOptions.IgnoreCase)
            && Regex.IsMatch(pageText, @"Moneda\s+del\s+pago", RegexOptions.IgnoreCase);

        /// <summary>The text of the page's left half followed by its right half's, each column read on its own.</summary>
        private static string ColumnOrderedText(PdfPage page)
        {
            Rectangle box = page.GetPageSize();
            float halfWidth = box.GetWidth() / 2;

            string ColumnText(float left) => PdfTextExtractor.GetTextFromPage(page,
                new FilteredTextEventListener(new LocationTextExtractionStrategy(),
                    new TextRegionEventFilter(new Rectangle(left, box.GetBottom(), halfWidth, box.GetHeight()))));

            return ColumnText(box.GetLeft()) + "\n" + ColumnText(box.GetLeft() + halfWidth);
        }

        /// <summary>
        /// The bank stores the issuer's name in 35-character lines: the first fills the "Nombre del emisor" cell
        /// (wrapped on screen), the rest is printed at the start of the "Dirección" column next to it.
        /// </summary>
        private const int IssuerNameLineLength = 35;

        /// <summary>
        /// The fields of an incoming-transfer detail, from <see cref="ColumnOrderedText"/> (left column, then
        /// right). There is no concept. E.g., left column:
        /// <c>Detalles del crédito</c> / ... / <c>Fecha de liquidación 15 Jan 2026</c> / ... /
        /// <c>Moneda del pago MXN</c> / <c>Monto 12,345.67</c> / ... / <c>Nombre del emisor</c> /
        /// <c>PROVEEDOR EJEMPLO DE</c> / <c>SERVICIOS INDUSTRIALES S</c> / <c>CLABE emisor 000...</c>;
        /// right column: ... / <c>Dirección</c> / <c>A DE CV AV EJEMPLO</c>.
        /// </summary>
        internal static void ExtractIncomingTransferDataPoints(string text, out string amount, out string vendorName, out string currency, out string date)
        {
            amount = string.Empty;
            vendorName = string.Empty;
            currency = string.Empty;
            date = string.Empty;

            // The settlement date of the credit, e.g. "15 Jan 2026"; the debit section's is "No disponible"
            Match dateMatch = Regex.Match(text, @"Detalles\s+del\s+cr[eé]dito.*?Fecha\s+de\s+liquidaci[oó]n[ \t]+([^\r\n]*)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (dateMatch.Success)
            {
                date = ParseDayMonthNameYear(dateMatch.Groups[1].Value);
            }

            Match currencyMatch = Regex.Match(text, @"Moneda\s+del\s+pago[ \t]+([A-Za-z]{3})\b", RegexOptions.IgnoreCase);
            if (currencyMatch.Success)
            {
                currency = currencyMatch.Groups[1].Value.ToUpperInvariant();
                if (currency == "MXP") { currency = "MXN"; }
            }

            // "Monto" right under "Moneda del pago" (the header's "Moneda/ Monto" uses a decimal comma)
            Match amountMatch = Regex.Match(text,
                @"Moneda\s+del\s+pago[^\r\n]*\r?\n[ \t]*Monto[ \t]+([0-9]{1,3}(?:,[0-9]{3})*\.[0-9]{2}|[0-9]+\.[0-9]{2})\b",
                RegexOptions.IgnoreCase);
            if (amountMatch.Success)
            {
                amount = amountMatch.Groups[1].Value;
            }

            vendorName = ExtractIssuerName(text);
        }

        /// <summary>
        /// The "Nombre del emisor" value (on the label's line and/or the lines below it, up to the next label),
        /// plus, when it fills a whole <see cref="IssuerNameLineLength"/>-character line, the first word of the
        /// "Dirección" column, which continues it: "... SERVICIOS IN" + "DUSTRIALES". The legal suffix is kept.
        /// </summary>
        private static string ExtractIssuerName(string text)
        {
            Match labelMatch = Regex.Match(text, @"Nombre\s+del\s+emisor[ \t]*([^\r\n]*)", RegexOptions.IgnoreCase);
            if (!labelMatch.Success) return string.Empty;

            var nameLines = new List<string> { labelMatch.Groups[1].Value.Trim() };
            int nextLine = text.IndexOf('\n', labelMatch.Index);
            if (nextLine >= 0)
            {
                nameLines.AddRange(text[(nextLine + 1)..].Split('\n')
                    .Select(line => line.Trim())
                    .TakeWhile(line => line.Length > 0
                        && !Regex.IsMatch(line, @"^(?:CLABE|Banco|C[oó]digo|Direcci[oó]n|Nombre)\b", RegexOptions.IgnoreCase))
                    .Take(3));
            }

            string name = string.Join(" ", nameLines.Where(line => line.Length > 0));
            if (name.Length == 0) return string.Empty;

            int printedLength = name.Length;

            // "MEX,SA DE CV": the suffix is a word of its own
            name = Regex.Replace(name, @",\s*", ", ");

            // The name filled its line: 35 characters, or 34 when the 35th was a space (trimmed away)
            if (printedLength is IssuerNameLineLength or IssuerNameLineLength - 1)
            {
                // The first "Dirección" is the issuer's; its value sits on the label's line or the one below
                Match addressMatch = Regex.Match(text, @"^[ \t]*Direcci[oó]n\b[ \t]*([^\r\n]*)(?:\r?\n[ \t]*([^\r\n]*))?",
                    RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (addressMatch.Success)
                {
                    string address = addressMatch.Groups[1].Value.Trim();
                    if (address.Length == 0) address = addressMatch.Groups[2].Value.Trim();

                    if (address.Length > 0 && !Regex.IsMatch(address, @"^(?:Direcci[oó]n|P[aá]gina)\b", RegexOptions.IgnoreCase))
                    {
                        name = ContinueIssuerName(name, address.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                            mayCutWord: printedLength == IssuerNameLineLength);
                    }
                }
            }

            // The bank prints "Ñ" as an unknown character ("DISE�O")
            name = name.Replace('\uFFFD', 'N');

            // Unlike the other layouts the legal suffix is kept, as printed ("SA DE CV", "S. DE R.L. DE C.V.").
            // Only the name before it is healed: the healing would weld a lone "S" or "SA" onto the word before it.
            string[] words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int suffixStart = LegalSuffixStart(words);
            string core = CleanseAndHealText(string.Join(" ", words[..suffixStart])).TrimEnd(',', ' ');
            string suffix = string.Join(" ", words[suffixStart..]);

            return $"{core} {suffix}".Trim();
        }

        /// <summary>
        /// Adds what goes on in the "Dirección" column to an issuer name that filled its line: the rest of a word
        /// cut by the line break ("... SERVICIOS IN" + "DUSTRIALES", no space), then the rest of the legal
        /// suffix ("... INTERNACIONAL SA" + "DE CV", with spaces), stopping at the first word of the actual address.
        /// </summary>
        private static string ContinueIssuerName(string name, string[] addressWords, bool mayCutWord)
        {
            int next = 0;
            string[] nameWords = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool endsInSuffix = LegalSuffixStart(nameWords) < nameWords.Length;

            // The suffix is already complete: what follows is the actual address
            if (endsInSuffix && IsLegalSuffixEnd(nameWords[^1])) return name;

            // The line break is a fixed-width cut, so a cut word goes on without a space. After a suffix word that
            // is only the case for a lone letter: "C" + "V", "S" + "ERVICIOS", but not "S" + "DE RL" or "SA" + "AV"
            if (mayCutWord)
            {
                string lastWord = nameWords[^1];
                bool cutsWord = !endsInSuffix
                    || IsLegalSuffixWord(lastWord + addressWords[0])
                    || (lastWord.Length == 1 && !IsLegalSuffixWord(addressWords[0]));
                if (cutsWord)
                {
                    name += addressWords[next++];
                    nameWords = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    endsInSuffix = LegalSuffixStart(nameWords) < nameWords.Length;
                    if (endsInSuffix && IsLegalSuffixEnd(nameWords[^1])) return name;
                }
            }

            var suffixWords = new List<string>();
            while (next < addressWords.Length && IsLegalSuffixWord(addressWords[next])
                && (endsInSuffix || suffixWords.Count > 0 || IsLegalSuffixFirstWord(addressWords[next])))
            {
                suffixWords.Add(addressWords[next++]);

                // "CV" / "SC" end a suffix; the address may go on with another "DE" ("DE CV DE LA PAZ")
                if (IsLegalSuffixEnd(suffixWords[^1])) break;
            }

            // A "DE" the address goes on with ("SA" + "DE LA PAZ 12") is not part of the suffix
            if (next < addressWords.Length)
            {
                while (suffixWords.Count > 0 && Regex.IsMatch(suffixWords[^1], @"^DE?$", RegexOptions.IgnoreCase))
                {
                    suffixWords.RemoveAt(suffixWords.Count - 1);
                }
            }

            return suffixWords.Count > 0 ? $"{name} {string.Join(" ", suffixWords)}" : name;
        }

        /// <summary>
        /// Index of the first word of the legal suffix that ends the name (words.Length when there is none): the
        /// trailing run of suffix words, from its first "S..." word on ("SA DE CV", "S DE RL", "S.A. DE C.",
        /// "SA DE" cut short by the bank). A trailing "DE" or "A" on its own is part of the name.
        /// </summary>
        private static int LegalSuffixStart(string[] words)
        {
            int runStart = words.Length;
            while (runStart > 0 && IsLegalSuffixWord(words[runStart - 1])) runStart--;

            for (int i = runStart; i < words.Length; i++)
            {
                if (IsLegalSuffixFirstWord(words[i])) return i;
            }

            return words.Length;
        }

        // Words of a legal-entity suffix, with or without dots: S, SA, SAB, SAPI, SC, DE, RL, CV, their pieces, and "DE" run into the next word
        private static bool IsLegalSuffixWord(string word) =>
            Regex.IsMatch(word.Replace(".", ""), @"^(?:S|SA|SAB|SAPI|SC|SRL|DE|D|RL|R|L|CV|C|V|A|DERL|DECV|DEC)$", RegexOptions.IgnoreCase);

        private static bool IsLegalSuffixFirstWord(string word) =>
            Regex.IsMatch(word.Replace(".", ""), @"^(?:S|SA|SAB|SAPI|SC|SRL)$", RegexOptions.IgnoreCase);

        private static bool IsLegalSuffixEnd(string word) =>
            Regex.IsMatch(word.Replace(".", ""), @"^(?:CV|DECV|SC)$", RegexOptions.IgnoreCase);

        private static readonly Dictionary<string, int> MonthAbbreviations = new(StringComparer.OrdinalIgnoreCase)
        {
            ["JAN"] = 1, ["ENE"] = 1, ["FEB"] = 2, ["MAR"] = 3, ["APR"] = 4, ["ABR"] = 4, ["MAY"] = 5, ["JUN"] = 6,
            ["JUL"] = 7, ["AUG"] = 8, ["AGO"] = 8, ["SEP"] = 9, ["SET"] = 9, ["OCT"] = 10, ["NOV"] = 11,
            ["DEC"] = 12, ["DIC"] = 12
        };

        /// <summary>"15 Jan 2026" (English or Spanish month, abbreviated or not) → "20260115"; anything else → empty.</summary>
        internal static string ParseDayMonthNameYear(string text)
        {
            Match match = Regex.Match(text, @"^\s*(\d{1,2})\s+([A-Za-z]{3})[A-Za-z]*\.?\s+(\d{4})\b");
            if (!match.Success || !MonthAbbreviations.TryGetValue(match.Groups[2].Value, out int month)) return string.Empty;

            int day = int.Parse(match.Groups[1].Value);
            int year = int.Parse(match.Groups[3].Value);
            if (day < 1 || day > DateTime.DaysInMonth(year, month)) return string.Empty;

            return new DateTime(year, month, day).ToString("yyyyMMdd");
        }
        #endregion

        private static readonly HashSet<string> LegalSuffixWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "S", "SA", "DE", "RL", "C", "V", "CV", "SAPI", "SC"
        };

        /// <summary>
        /// TWO-COLUMN LAYOUT: both "Titular de la cuenta:" labels share one line and each name wraps onto the
        /// lines below, where the text extractor emits the ordering party's remainder first and the payee's
        /// after it on the same line, e.g.
        /// <c>Titular de la cuenta: EMPRESA DEMO S DE RL DE  Titular de la cuenta: ARRENDADORA EJEMPLO DEL</c> /
        /// <c>CV CENTRO</c>. The ordering party is the client, so the leading words that continue the client's
        /// name ("Nombre del Cliente:", wrapped lines included), plus the legal suffix up to "CV" that the
        /// header may leave out, belong to the left column; the rest of each line is the payee's (" CENTRO").
        /// Continuation lines start at the left margin and hold no label; the next field line is indented.
        /// Returns an empty string when there is nothing to add.
        /// </summary>
        internal static string WrappedPayeeNameRemainder(string pageText, Match twoLabelMatch)
        {
            // Labels on separate lines are a different layout
            if (twoLabelMatch.Value.Contains('\n')) return string.Empty;

            int lineStart = pageText.LastIndexOf('\n', twoLabelMatch.Index) + 1;
            int lineEnd = pageText.IndexOf('\n', twoLabelMatch.Index);
            if (lineEnd < 0) return string.Empty;

            Match columnsMatch = Regex.Match(pageText[lineStart..lineEnd],
                @"(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):(.*?)(?:Titular\s+de\s+la\s+cuenta|Nombre\s+del\s+beneficiario):",
                RegexOptions.IgnoreCase);
            if (!columnsMatch.Success) return string.Empty;

            string client = CompanyNameMatcher.Normalize(ExtractWrappedClientName(pageText));
            string left = CompanyNameMatcher.Normalize(columnsMatch.Groups[1].Value);
            var payee = new System.Text.StringBuilder();

            foreach (string line in WrappedLinesAfter(pageText, lineEnd + 1))
            {
                string[] tokens = Regex.Replace(line, @"Dato\s*no\s*verificado.*$", "", RegexOptions.IgnoreCase)
                    .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

                int taken = 0;
                while (taken < tokens.Length)
                {
                    string candidate = left + CompanyNameMatcher.Normalize(tokens[taken]);
                    bool continuesClient = client.Length > 0 && client.StartsWith(candidate, StringComparison.Ordinal);
                    bool trailingSuffix = (client.Length == 0 || left.StartsWith(client, StringComparison.Ordinal))
                        && !left.EndsWith("CV", StringComparison.Ordinal)
                        && LegalSuffixWords.Contains(tokens[taken]);

                    if (!continuesClient && !trailingSuffix) break;

                    left = candidate;
                    taken++;
                }

                foreach (string token in tokens.Skip(taken))
                {
                    payee.Append(' ').Append(token);
                }
            }

            return payee.ToString();
        }

        /// <summary>The bank cuts payee names in the two-column layout at this many characters.</summary>
        private const int PayeeNameMaxLength = 30;

        /// <summary>
        /// <see cref="StripCompanySuffix"/> + <see cref="CleanseAndHealText"/>, except that a 1–2 letter word
        /// ending a name the bank cut at <see cref="PayeeNameMaxLength"/> characters is what is left of the
        /// last word ("SEGUROS EJEMPLO NE W YORK LI" → "... NEW YORK LI"), not a fragment to weld onto the word
        /// before it. Only when no suffix was cut off: "... QUERETA RO SA" still heals to "QUERETARO".
        /// </summary>
        internal static string CleanTwoColumnPayeeName(string rawName)
        {
            string stripped = StripCompanySuffix(rawName);
            Match cutOffWord = Regex.Match(rawName, @"\s([A-Za-z]{1,2})\s*$");

            bool cutAtMaxLength = Regex.Replace(rawName, @"\s+", " ").Trim().Length == PayeeNameMaxLength;
            if (cutAtMaxLength && cutOffWord.Success && stripped.Trim() == rawName.Trim())
            {
                return CleanseAndHealText(rawName[..cutOffWord.Index]) + " " + cutOffWord.Groups[1].Value;
            }

            // A suffix cut right after a comma ("... ONAL,SA D") leaves the comma behind
            return CleanseAndHealText(stripped).TrimEnd(',', ' ');
        }

        /// <summary>The full "Nombre del Cliente:" value, wrapped lines included, or an empty string.</summary>
        private static string ExtractWrappedClientName(string pageText)
        {
            Match clientMatch = Regex.Match(pageText, @"Nombre\s+del\s+Cliente:[ \t]*([^\r\n]*)", RegexOptions.IgnoreCase);
            if (!clientMatch.Success) return string.Empty;

            int nextLine = pageText.IndexOf('\n', clientMatch.Index);
            return nextLine < 0
                ? clientMatch.Groups[1].Value
                : string.Join(" ", WrappedLinesAfter(pageText, nextLine + 1).Prepend(clientMatch.Groups[1].Value));
        }

        /// <summary>
        /// The lines from <paramref name="start"/> on that continue a wrapped value: non-blank, starting at the
        /// left margin and holding no "Label:" (a trailing "Dato no verificado..." aside). Stops at the first other.
        /// </summary>
        private static IEnumerable<string> WrappedLinesAfter(string pageText, int start)
        {
            if (start >= pageText.Length) yield break;

            foreach (string rawLine in pageText[start..].Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                bool isWrapped = line.Length > 0
                    && !char.IsWhiteSpace(line[0])
                    && !Regex.Replace(line, @"Dato\s*no\s*verificado.*$", "", RegexOptions.IgnoreCase).Contains(':');

                if (!isWrapped) yield break;
                yield return line;
            }
        }

        /// <summary>
        /// The wrapped lines of a reason. Besides <see cref="WrappedLinesAfter"/>'s rules they must be upper case:
        /// reasons are printed in capitals, while unindented lines that are not part of them are section headers
        /// ("Datos de confirmación de la transferencia") or the start of a label wrapped before its colon
        /// ("Fecha y hora de" / "Alta: ...").
        /// </summary>
        private static IEnumerable<string> WrappedReasonLinesAfter(string pageText, int start) =>
            WrappedLinesAfter(pageText, start)
                .TakeWhile(line => !line.Any(char.IsLower) && !line.StartsWith("DETALLES", StringComparison.Ordinal));

        internal static string CleanVendorName(string rawVendor)
        {
            if (string.IsNullOrWhiteSpace(rawVendor)) return string.Empty;

            string cleaned = CleanseAndHealText(rawVendor).Trim();

            // 1. If 'Importe' or other fields were merged onto the same line without spaces, strip them first
            cleaned = Regex.Split(cleaned, @"(?:Importe|Monto|Fecha|Referencia|$)", RegexOptions.IgnoreCase)[0].Trim();

            // 2. Known banking/payroll suffixes to remove from the end of the name
            string[] trailingNoiseKeywords =
            [
                "NOMINA",
                "NOM",
                "SPEI",
                "TEF",
                "PAGO",
                "TERCEROS",
                "PROVEEDOR",
                "SAPIDECV"
            ];

            foreach (var keyword in trailingNoiseKeywords)
            {
                // Matches the keyword at the end of the string ($), 
                // whether separated by space (\b) or directly glued onto the last word (?<=[A-ZÁÉÍÓÚÑ])
                string pattern = $@"(?:\b|(?<=[A-ZÁÉÍÓÚÑ]))" + Regex.Escape(keyword) + @"\s*$";
                cleaned = Regex.Replace(cleaned, pattern, "", RegexOptions.IgnoreCase).Trim();
            }

            return cleaned;
        }
    }
}
