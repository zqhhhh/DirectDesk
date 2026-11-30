using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void FixtureArchive(string path,Dictionary<string,string> entries)
        {
            using(var stream=File.Create(path)) using(var archive=new ZipArchive(stream,ZipArchiveMode.Create))
                foreach(var item in entries) using(var writer=new StreamWriter(archive.CreateEntry(item.Key).Open(),new UTF8Encoding(false))) writer.Write(item.Value);
        }
        private static string FixtureRelations(string kind,string target)
        {
            return "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/"+kind+"' Target='"+target+"'/></Relationships>";
        }
        private static void FormatSamples(string dir)
        {
            File.WriteAllText(Path.Combine(dir,"文字 UTF8.txt"),"网页文字\r\n聊天 🙂",new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(dir,"空文件.bin"),new byte[0]);
            using(var bitmap=new Bitmap(16,16))
            {
                bitmap.SetPixel(7,7,Color.Teal); bitmap.Save(Path.Combine(dir,"示例图.png"),ImageFormat.Png); bitmap.Save(Path.Combine(dir,"照片.jpg"),ImageFormat.Jpeg);
            }
            const string start="<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>";
            const string word="http://schemas.openxmlformats.org/wordprocessingml/2006/main",sheet="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            FixtureArchive(Path.Combine(dir,"说明.docx"),new Dictionary<string,string>{
                {"[Content_Types].xml",start+"<Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>"},
                {"_rels/.rels",FixtureRelations("officeDocument","word/document.xml")},
                {"word/document.xml","<w:document xmlns:w='"+word+"'><w:body><w:p><w:r><w:t>文字</w:t></w:r></w:p></w:body></w:document>"} });
            FixtureArchive(Path.Combine(dir,"表格.xlsx"),new Dictionary<string,string>{
                {"[Content_Types].xml",start+"<Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>"},
                {"_rels/.rels",FixtureRelations("officeDocument","xl/workbook.xml")},{"xl/_rels/workbook.xml.rels",FixtureRelations("worksheet","worksheets/sheet1.xml")},
                {"xl/workbook.xml","<workbook xmlns='"+sheet+"' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Sheet1' sheetId='1' r:id='rId1'/></sheets></workbook>"},
                {"xl/worksheets/sheet1.xml","<worksheet xmlns='"+sheet+"'><sheetData><row r='1'><c r='A1'><v>42</v></c></row></sheetData></worksheet>"} });
            FixtureArchive(Path.Combine(dir,"归档.zip"),new Dictionary<string,string>{{"一层/二层/说明.txt","压缩目录样本"}});
            var pdf=new StringBuilder("%PDF-1.4\n"); var offsets=new List<int>();
            foreach(string obj in new[]{"<< /Type /Catalog /Pages 2 0 R >>","<< /Type /Pages /Kids [3 0 R] /Count 1 >>","<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Resources << >> >>"})
            { offsets.Add(pdf.Length);pdf.Append(offsets.Count+" 0 obj\n"+obj+"\nendobj\n"); }
            int xref=pdf.Length;pdf.Append("xref\n0 4\n0000000000 65535 f \n");
            foreach(int offset in offsets) pdf.Append(offset.ToString("D10",CultureInfo.InvariantCulture)+" 00000 n \n");
            pdf.Append("trailer\n<< /Size 4 /Root 1 0 R >>\nstartxref\n"+xref+"\n%%EOF\n");
            File.WriteAllText(Path.Combine(dir,"文档.pdf"),pdf.ToString(),Encoding.ASCII);
        }
        private static void FileFormatsCheck(string root)
        {
            string home=Path.Combine(root,"format-host"),source=Path.Combine(root,"format-source"),output=Path.Combine(root,"format-copies");
            Directory.CreateDirectory(source);Directory.CreateDirectory(output);FormatSamples(source);
            var opts=new ExchangeOptions{Directory=Path.Combine(home,"shared")};
            using(var host=new HostService(Vault.GetIdentity(home,false),IPAddress.Loopback,0,TestSource(),false,opts,true,new TrustedDevices(home),AllowOnce))
            using(var viewer=new ViewerConnection(Path.Combine(root,"format-viewer")))
            {
                var link=host.Invitation; viewer.OpenMode(link,0,SessionMode.Files);
                using(var receiver=new Receiver(viewer)) using(var hash=SHA256.Create())
                    foreach(string file in Directory.GetFiles(source))
                    {
                        string name=Path.GetFileName(file),dest=Path.Combine(output,name);
                        using(var sender=new FileClient(link,viewer.Ticket)) Require(sender.Upload(file,null)==name,"upload renamed "+name);
                        using(var getter=new FileClient(link,viewer.Ticket)) getter.Download(name,dest,null);
                        var expected=hash.ComputeHash(File.ReadAllBytes(file));
                        Require(expected.SequenceEqual(hash.ComputeHash(File.ReadAllBytes(Path.Combine(opts.Directory,name)))) &&
                            expected.SequenceEqual(hash.ComputeHash(File.ReadAllBytes(dest))),"file did not round-trip byte-for-byte: "+name);
                    }
            }
        }
    }
}
