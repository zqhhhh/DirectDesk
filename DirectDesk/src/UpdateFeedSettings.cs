using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DirectDesk
{
    internal static class UpdateFeedSettings
    {
        private static string Preference(string directory) { return Path.Combine(directory,"update-address.dat"); }

        internal static string Load()
        {
            try
            {
                var bytes=Vault.Read(Preference(Vault.DirectoryPath));
                if(bytes!=null && bytes.Length<=2048)
                {
                    string saved=ApplicationUpdate.NormalizeHttpsFeed(Encoding.UTF8.GetString(bytes));
                    if(saved!=null) return saved;
                }
            }
            catch(ArgumentException) { }
            catch(CryptographicException) { }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
            return DefaultAddress();
        }

        internal static string Save(string directory,string address)
        {
            string value=ApplicationUpdate.NormalizeHttpsFeed(address);
            Vault.Write(Preference(directory),Encoding.UTF8.GetBytes(value ?? ""));
            return value ?? DefaultAddress();
        }

        private static string DefaultAddress()
        {
            using(var source=typeof(UpdateFeedSettings).Assembly.GetManifestResourceStream("DirectDesk.UpdateEndpoint"))
            {
                if(source==null) return null;
                using(var reader=new StreamReader(source)) return ApplicationUpdate.NormalizeHttpsFeed(reader.ReadToEnd());
            }
        }
    }

    internal sealed class CompanyUpdateSettings
    {
        internal readonly string Host, Domain, Share;
        internal readonly IPAddress Address;
        internal string NamedPath { get { return @"\\"+Host+@"\"+Share; } }
        internal string LanPath { get { return @"\\"+Address+@"\"+Share; } }

        private CompanyUpdateSettings(string host,IPAddress address,string domain,string share)
        { Host=host; Address=address; Domain=domain; Share=share; }

        internal static CompanyUpdateSettings Load()
        {
            using(var source=Assembly.GetExecutingAssembly().GetManifestResourceStream("DirectDesk.CompanyUpdateConfig"))
            {
                if(source==null) return null;
                using(var reader=new StreamReader(source))
                {
                    string host=reader.ReadLine(), ip=reader.ReadLine(), domain=reader.ReadLine(), share=reader.ReadLine();
                    IPAddress address;
                    if(Uri.CheckHostName(host ?? "")!=UriHostNameType.Dns || !IPAddress.TryParse(ip,out address) ||
                        address.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork ||
                        Uri.CheckHostName(domain ?? "")!=UriHostNameType.Dns ||
                        !Regex.IsMatch(share ?? "",@"\A[A-Za-z0-9_-]{1,80}\z") || reader.ReadLine()!=null) return null;
                    return new CompanyUpdateSettings(host,address,domain,share);
                }
            }
        }
    }
}
