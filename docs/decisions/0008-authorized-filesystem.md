# 0008. Authorize one physical filesystem root per objective

Accepted for Task 07.

Use a trusted Windows folder picker and session grants for one fixed local NTFS root per task. Keep the existing per-tool, per-scope policy and immutable approvals. Tools declare risk in the local registry. Text transfers, recoverable removal and restoration require high-impact review. File content and model proposals are untrusted. Use handle-relative opens and exclusive creates, compare canonical paths and physical identities, and revalidate inputs after review. Verification inspects newly opened targets and compares content or bounded directory fingerprints.

Choose a protected application recovery area over the Recycle Bin so availability and conflicts can be verified by AURA. Journal intent before mutation and publish verification and restoration markers separately. Retain the original object for edits and removals. Use no-replace renames for edit commits. An occupied or changed recovery destination fails closed. Leave partial effects and pending records visible. Clear only already restored history through trusted UI confirmation. Neither recovery nor the journal grants file access after a restart.

Offer user-visible local previews and separate, bounded, explicitly approved provider transfers. Document the storage and same-user threat boundaries, and block known authentication paths and discovered credential patterns. Keep V1.0.0 text-only. [Tool and verification details](../FILESYSTEM.md) · [Permission policy](../PERMISSIONS.md)
