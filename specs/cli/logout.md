# logout

## Description 

Use kiota logout to logout from a private repository containing API descriptions.

GitHub logout removes Kiota's local device-flow and personal-access-token credentials
and clears the temporary HTTP response cache, including downloaded API descriptions,
manifests and search indexes. Public cached responses are also cleared. Automatic
rollback snapshots under the temporary `kiota/backup` directory are deleted too,
including copies of `workspace.json`, `apimanifest.json` and `kiota-lock.json`.
Workspace configuration, lock files and description copies, explicitly downloaded
files and generated source are preserved. Logout does not revoke tokens at GitHub or
sign out browser sessions or other devices.

Cleanup failures are reported rather than treated as a successful logout. Close
other Kiota processes before logging out: active operations can need rollback
snapshots, hold cache files open or populate temporary data again. Cache and backup
cleanup refuse unsafe directory ownership, permissions, symbolic links and junctions
rather than following them.

The HTTP cache also rejects rooted/traversing path components, symbolic links and
junctions when reading or writing responses. Cache directories and existing files
must have trusted ownership and no untrusted write access. Newly cached responses are
created with private permissions and published atomically. Trusted legacy HTTP cache
files may retain read-only access grants; credential files still require private
permissions. If an open cache reader prevents replacement, the downloaded response is
returned and the cache-write failure is logged.

## Parameters

| Parameters | Required | Example | Description | Telemetry |
| -- | -- | -- | -- | -- |
| `search-provider` | Yes | github | The search provided to login with. | Yes |
| `--log-level \| --ll` | No | Critical | The log level to use when logging messages to the main output. Options available: Critical, Debug, Error, Information, None, Trace & Warning. Defaults to `Warning`. | Yes |

## Usage

```bash
kiota logout github
```