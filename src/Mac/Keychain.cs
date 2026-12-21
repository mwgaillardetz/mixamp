using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mixamp.Core;

namespace Mixamp;

sealed class Keychain(Store store, string preference = "plexKeychainAccount", string service = "Mixamp Plex")
{
    const string Security = "/System/Library/Frameworks/Security.framework/Security";
    const string LegacyAccount = "Plex account";
    const int NotFound = -25300;
    [DllImport(Security)] static extern int SecKeychainFindGenericPassword(nint keychain,uint serviceLength,string service,uint accountLength,string account,out uint length,out nint password,out nint item);
    [DllImport(Security)] static extern int SecKeychainItemFreeContent(nint attributes,nint data);
    [DllImport(Security)] static extern int SecKeychainFindGenericPassword(nint keychain,uint serviceLength,string service,uint accountLength,string account,nint length,nint password,out nint item);
    [DllImport(Security)] static extern int SecKeychainItemDelete(nint item);
    [DllImport(Security)] static extern int SecKeychainItemModifyAttributesAndData(nint item,nint attributes,uint length,byte[] password);
    [DllImport(Security)] static extern int SecKeychainAddGenericPassword(nint keychain,uint serviceLength,string service,uint accountLength,string account,uint length,byte[] password,nint item);
    [DllImport(Security)] static extern int SecKeychainGetUserInteractionAllowed(out byte allowed);
    [DllImport(Security)] static extern int SecKeychainSetUserInteractionAllowed(byte allowed);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] static extern void CFRelease(nint obj);

    string? sessionLogin;
    public string? SaveWarning { get; private set; }

    // Older installations used a fixed account name. Only the item name goes in preferences.
    string AccountName => store.Get("installation",preference) ?? (preference == "plexKeychainAccount" ? LegacyAccount : "");

    public string? Read(bool allowPrompt)
    {
        if (sessionLogin != null) return sessionLogin;
        var name = AccountName;
        if (name.Length == 0) return null;
        int status = SecKeychainGetUserInteractionAllowed(out byte allowed);
        if (status == 0) status = SecKeychainSetUserInteractionAllowed(allowPrompt ? (byte)1 : (byte)0);
        if (status == 0)
        {
            try
            {
                status = SecKeychainFindGenericPassword(0,(uint)service.Length,service,(uint)name.Length,name,out var length,out var data,out var item);
                try
                {
                    if (status == 0 && length > 0) return sessionLogin=Marshal.PtrToStringUTF8(data,checked((int)length));
                    if (status is 0 or NotFound) return null;
                }
                finally
                {
                    if (data != 0) SecKeychainItemFreeContent(0,data);
                    if (item != 0) CFRelease(item);
                }
            }
            finally { SecKeychainSetUserInteractionAllowed(allowed); }
        }
        if(status==-128)throw new IOException("Keychain approval canceled. Reconnect to try again.");
        throw new IOException($"Keychain could not read the saved login (macOS {status}). Reconnect to replace the saved login.");
    }

    public bool HasItem => AccountName.Length>0;

    // Unlike Plex sign-out, forgetting an MA token must remove the actual secret.
    // Update the existing item in place so rotations don't leave old tokens behind.
    public void ReplaceSecret(string? secret)
    {
        var name=AccountName;
        if(name.Length>0)
        {
            int status=SecKeychainFindGenericPassword(0,(uint)service.Length,service,(uint)name.Length,name,0,0,out var item);
            try
            {
                if(status==0)
                {
                    if(secret==null)status=SecKeychainItemDelete(item);
                    else
                    {
                        var bytes=Encoding.UTF8.GetBytes(secret);
                        try { status=SecKeychainItemModifyAttributesAndData(item,0,(uint)bytes.Length,bytes); }
                        finally { CryptographicOperations.ZeroMemory(bytes); }
                    }
                }
                if(status is not (0 or NotFound))throw new IOException($"Could not update Keychain (macOS {status}).");
                if(status==0 && secret!=null){sessionLogin=secret;return;}
            }
            finally { if(item!=0)CFRelease(item); }
        }
        sessionLogin=null;
        Write(secret);
        if(SaveWarning!=null){sessionLogin=null;throw new IOException("Keychain could not save the Music Assistant token.");}
    }

    public void Write(string? token)
    {
        if (token != null && token == sessionLogin && SaveWarning == null) return;
        sessionLogin = token;
        SaveWarning = null;
        if (token == null)
        {
            // Plex has already revoked this token. Skip its item on the next sign-in.
            store.Set("installation",preference,"");
            return;
        }

        // Create an item owned by this build. Switch the pointer only after the write succeeds.
        var name = service + " account " + Guid.NewGuid().ToString("N");
        var bytes = Encoding.UTF8.GetBytes(token);
        int status;
        try { status = SecKeychainAddGenericPassword(0,(uint)service.Length,service,(uint)name.Length,name,(uint)bytes.Length,bytes,0); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (status == 0) store.Set("installation",preference,name);
        else SaveWarning = $"Connected for this session. Keychain could not save the login (macOS {status}).";
    }
}
