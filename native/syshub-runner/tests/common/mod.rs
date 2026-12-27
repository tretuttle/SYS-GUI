use std::io;
use std::ptr;

use syshub_runner::trust::UserRights;
use syshub_runner::win32::{OwnedHandle, is_current_process_elevated};

/// The rights that the user's programs have when they run without administrator rights. Windows gives an
/// elevated test the linked token of the user only when the user signed in with UAC, which a session over
/// SSH does not. So an elevated test makes a token like it: the same groups, with Administrators for
/// denial only, at medium integrity.
pub fn rights_of_the_users_other_programs() -> UserRights {
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Security::{
        CreateRestrictedToken, CreateWellKnownSid, DISABLE_MAX_PRIVILEGE, SID_AND_ATTRIBUTES,
        SetTokenInformation, TOKEN_ADJUST_DEFAULT, TOKEN_ASSIGN_PRIMARY, TOKEN_DUPLICATE,
        TOKEN_MANDATORY_LABEL, TOKEN_QUERY, TokenIntegrityLevel, WinBuiltinAdministratorsSid,
        WinMediumLabelSid,
    };
    use windows_sys::Win32::System::SystemServices::SE_GROUP_INTEGRITY;
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    if !is_current_process_elevated() {
        return UserRights::Runner;
    }
    unsafe {
        let mut own: HANDLE = ptr::null_mut();
        let access = TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT;
        assert_ne!(OpenProcessToken(GetCurrentProcess(), access, &mut own), 0);
        let own = OwnedHandle::new(own).expect("token");

        let mut administrators = [0u8; 68];
        let mut size = administrators.len() as u32;
        assert_ne!(CreateWellKnownSid(WinBuiltinAdministratorsSid, ptr::null_mut(), administrators.as_mut_ptr().cast(), &mut size), 0);
        let denied = [SID_AND_ATTRIBUTES { Sid: administrators.as_mut_ptr().cast(), Attributes: 0 }];
        let mut linked: HANDLE = ptr::null_mut();
        assert_ne!(CreateRestrictedToken(own.raw(), DISABLE_MAX_PRIVILEGE, 1, denied.as_ptr(), 0, ptr::null(), 0, ptr::null(), &mut linked), 0);
        let linked = OwnedHandle::new(linked).expect("token");

        let mut medium = [0u8; 68];
        let mut size = medium.len() as u32;
        assert_ne!(CreateWellKnownSid(WinMediumLabelSid, ptr::null_mut(), medium.as_mut_ptr().cast(), &mut size), 0);
        let label = TOKEN_MANDATORY_LABEL { Label: SID_AND_ATTRIBUTES { Sid: medium.as_mut_ptr().cast(), Attributes: SE_GROUP_INTEGRITY as u32 } };
        let size = (size_of::<TOKEN_MANDATORY_LABEL>() + medium.len()) as u32;
        assert_ne!(SetTokenInformation(linked.raw(), TokenIntegrityLevel, (&raw const label).cast(), size), 0, "{}", io::Error::last_os_error());

        UserRights::like_linked(&own, &linked).expect("rights like the linked token")
    }
}
