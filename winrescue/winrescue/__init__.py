"""WinRescue — offline Windows account recovery.

A portable, stdlib-only tool that edits the offline registry (SAM, SOFTWARE,
SYSTEM, SECURITY, DEFAULT, NTUSER.DAT) of an installed Windows to reset
passwords, unlock/enable accounts, promote to administrator, create local
admin accounts, and convert Microsoft-account (MSA) logins to local accounts.

Runs inside Windows PE (via ``reg.exe load`` + ``winreg``) and, for
development/tests, on Linux via ``hivex``.
"""

__version__ = "1.0.0"
__all__ = ["__version__"]
