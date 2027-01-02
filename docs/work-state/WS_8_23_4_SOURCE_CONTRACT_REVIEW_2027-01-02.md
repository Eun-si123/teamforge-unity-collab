# Source-only ws 8.23.4 contract review (2027-01-02)

This review applies only to the coordinated main-source dependency upgrade
for CVE-2026-162250 and CVE-2026-162251, not to any previously published ZIP.

Only the `ws` version and registry integrity in `release-contract.json`
changed. Product version, release identity, Unity and Node selections,
protocol versions, published candidate metadata and FIELD_BLOCKED status
remain identical. The registry integrity is the same in all three locks.

All 20 homepage locale manifests were reviewed for affected visible claims:
none contains the old or new ws version, or WebSocket-specific source copy.
Translated strings and all other reviewed sources remain unchanged. Only the
reviewed-source pin for `release-contract.json` was advanced to its new
blob. This is a narrow source-to-copy claim review, not native-speaker
translation certification; existing freshness and localization checks stay
active. No site deployment, release, or physical field evidence is claimed.
