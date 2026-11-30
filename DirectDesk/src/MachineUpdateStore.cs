using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DirectDesk
{
    // Elevated processes may start verified updates only from a store that standard tokens cannot modify.
    internal static class MachineUpdateStore
    {
        private static readonly SecurityIdentifier Admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        private static readonly SecurityIdentifier SystemSid=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        internal static string Folder { get { return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),"DirectDesk Updates"); } }
        internal static void EnsureRoot(string path)
        {
            if(!Directory.Exists(path))
            {
                var acl=new DirectorySecurity(); acl.SetOwner(Admins); acl.SetAccessRuleProtection(true,false);
                foreach(var id in new[]{Admins,SystemSid})
                    acl.AddAccessRule(new FileSystemAccessRule(id,FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
                Directory.CreateDirectory(path,acl);
            }
            Check(path,true);
        }
        internal static void Check(string path,bool directory)
        {
            UpdateRelease.Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0);
            const AccessControlSections sections=AccessControlSections.Access|AccessControlSections.Owner;
            FileSystemSecurity acl=directory ? (FileSystemSecurity)Directory.GetAccessControl(path,sections) : File.GetAccessControl(path,sections);
            var owner=acl.GetOwner(typeof(SecurityIdentifier));
            var allowed=acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Where(r=>r.AccessControlType==AccessControlType.Allow).ToArray();
            UpdateRelease.Require((Admins.Equals(owner) || SystemSid.Equals(owner)) && allowed.Length>0 &&
                allowed.All(r=>Admins.Equals(r.IdentityReference) || SystemSid.Equals(r.IdentityReference)));
        }
        internal static void OwnNewFile(string path)
        {
            var acl=new FileSecurity(); acl.SetOwner(Admins); File.SetAccessControl(path,acl); Check(path,false);
        }
        internal static void OwnNewDirectory(string path)
        {
            var acl=new DirectorySecurity(); acl.SetOwner(Admins); Directory.SetAccessControl(path,acl); Check(path,true);
        }
    }
}
