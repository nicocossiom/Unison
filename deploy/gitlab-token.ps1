<#
.SYNOPSIS
Gives the GitLab token the publishing scripts use: the variable GITLAB_TOKEN, or else the Windows credential Unison.GitLab.

.DESCRIPTION
The token is a GitLab personal access token with the api scope. Windows Credential Manager keeps it encrypted for the
Windows user; to save it (cmdkey asks for the token):

  cmdkey /generic:Unison.GitLab /user:<GitLab user name> /pass

Dot-source this file, then call Get-GitLabToken.
#>

function Get-GitLabToken {
    if ($env:GITLAB_TOKEN) { return $env:GITLAB_TOKEN }
    if (-not $IsWindows) { throw 'Set GITLAB_TOKEN to a GitLab token with the api scope.' }

    if (-not ('GitLabCredential' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class GitLabCredential
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    public static string Read(string target)
    {
        const int Generic = 1;
        if (!CredRead(target, Generic, 0, out IntPtr pointer))
        {
            return null;
        }
        try
        {
            Credential credential = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(pointer);
        }
    }
}
'@
    }

    $token = [GitLabCredential]::Read('Unison.GitLab')
    if (-not $token) {
        throw 'No GITLAB_TOKEN and no Windows credential Unison.GitLab; save it with: cmdkey /generic:Unison.GitLab /user:<GitLab user name> /pass'
    }
    $token
}
