using GentleSuite.Domain.Entities;
using GentleSuite.Infrastructure.Services;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace GentleSuite.Infrastructure.Pdf;

/// <summary>
/// Macht aus der Rechnungs-PDF eine ZUGFeRD-2.3-/Factur-X-Rechnung: PDF/A-3b mit eingebetteter factur-x.xml (Profil EN 16931)
/// und den Factur-X-XMP-Metadaten. Gilt nur für finale Rechnungen — Entwürfe bleiben normale PDFs.
/// Schlägt das Einbetten fehl, wird die normale PDF geliefert und ein Fehler geloggt: Rechnungsversand darf daran nie scheitern.
/// </summary>
public static class ZugferdPdf
{
    public const string AttachmentName = "factur-x.xml";

    public static byte[] Generate(Document document, Invoice inv, CompanySettings co, out string? error)
    {
        error = null;
        if (!inv.IsFinalized) return document.GeneratePdf();

        var dir = Path.Combine(Path.GetTempPath(), "gentlesuite-zugferd", Guid.NewGuid().ToString("N"));
        try
        {
            var xml = EInvoice.ToXml(inv, co, EInvoice.Format.ZugferdEn16931);
            Directory.CreateDirectory(dir);
            var pdfPath = Path.Combine(dir, "invoice.pdf");
            var xmlPath = Path.Combine(dir, AttachmentName);
            var outPath = Path.Combine(dir, "invoice-zugferd.pdf");

            document.WithSettings(new DocumentSettings { PDFA_Conformance = PDFA_Conformance.PDFA_3B }).GeneratePdf(pdfPath);
            File.WriteAllBytes(xmlPath, xml);

            DocumentOperation.LoadFile(pdfPath)
                .AddAttachment(new DocumentOperation.DocumentAttachment
                {
                    Key = "factur-x",
                    FilePath = xmlPath,
                    AttachmentName = AttachmentName,
                    MimeType = "text/xml",
                    Description = "Factur-X/ZUGFeRD-Rechnung (EN 16931)",
                    Relationship = DocumentOperation.DocumentAttachmentRelationship.Alternative,
                    CreationDate = DateTime.UtcNow,
                    ModificationDate = DateTime.UtcNow,
                })
                .ExtendMetadata(XmpMetadata)
                .Save(outPath);

            return File.ReadAllBytes(outPath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "ZUGFeRD-Einbettung für Rechnung {InvoiceNumber} fehlgeschlagen – normale PDF wird verwendet", inv.InvoiceNumber);
            error = $"{ex.GetType().Name}: {ex.Message}";
            return document.GeneratePdf();
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* Temp-Aufräumen ist best effort */ }
        }
    }

    /// <summary>Factur-X-1.07-/ZUGFeRD-2.3-XMP: Rechnungsangaben + PDF/A-Extension-Schema-Beschreibung (Pflicht für PDF/A-3).</summary>
    private const string XmpMetadata = """
<rdf:Description rdf:about="" xmlns:fx="urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#">
  <fx:DocumentType>INVOICE</fx:DocumentType>
  <fx:DocumentFileName>factur-x.xml</fx:DocumentFileName>
  <fx:Version>1.0</fx:Version>
  <fx:ConformanceLevel>EN 16931</fx:ConformanceLevel>
</rdf:Description>
<rdf:Description rdf:about="" xmlns:pdfaExtension="http://www.aiim.org/pdfa/ns/extension/" xmlns:pdfaSchema="http://www.aiim.org/pdfa/ns/schema#" xmlns:pdfaProperty="http://www.aiim.org/pdfa/ns/property#">
  <pdfaExtension:schemas>
    <rdf:Bag>
      <rdf:li rdf:parseType="Resource">
        <pdfaSchema:schema>Factur-X PDFA Extension Schema</pdfaSchema:schema>
        <pdfaSchema:namespaceURI>urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#</pdfaSchema:namespaceURI>
        <pdfaSchema:prefix>fx</pdfaSchema:prefix>
        <pdfaSchema:property>
          <rdf:Seq>
            <rdf:li rdf:parseType="Resource">
              <pdfaProperty:name>DocumentFileName</pdfaProperty:name>
              <pdfaProperty:valueType>Text</pdfaProperty:valueType>
              <pdfaProperty:category>external</pdfaProperty:category>
              <pdfaProperty:description>name of the embedded XML invoice file</pdfaProperty:description>
            </rdf:li>
            <rdf:li rdf:parseType="Resource">
              <pdfaProperty:name>DocumentType</pdfaProperty:name>
              <pdfaProperty:valueType>Text</pdfaProperty:valueType>
              <pdfaProperty:category>external</pdfaProperty:category>
              <pdfaProperty:description>INVOICE</pdfaProperty:description>
            </rdf:li>
            <rdf:li rdf:parseType="Resource">
              <pdfaProperty:name>Version</pdfaProperty:name>
              <pdfaProperty:valueType>Text</pdfaProperty:valueType>
              <pdfaProperty:category>external</pdfaProperty:category>
              <pdfaProperty:description>The actual version of the Factur-X XML schema</pdfaProperty:description>
            </rdf:li>
            <rdf:li rdf:parseType="Resource">
              <pdfaProperty:name>ConformanceLevel</pdfaProperty:name>
              <pdfaProperty:valueType>Text</pdfaProperty:valueType>
              <pdfaProperty:category>external</pdfaProperty:category>
              <pdfaProperty:description>The conformance level of the embedded Factur-X data</pdfaProperty:description>
            </rdf:li>
          </rdf:Seq>
        </pdfaSchema:property>
      </rdf:li>
    </rdf:Bag>
  </pdfaExtension:schemas>
</rdf:Description>
""";
}
