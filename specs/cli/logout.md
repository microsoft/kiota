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
rather than following them. Every existing ancestor of the configured temporary
directory must also prevent untrusted rename or replacement of the cleanup path.
Shared Unix temporary roots are accepted only when protected by the sticky bit, and
trusted symbolic-link aliases are resolved one hop at a time and validated before
cleanup. The same ancestor trust checks are applied before normal HTTP cache reads,
expiry handling and writes.

The HTTP cache also rejects rooted/traversing path components, symbolic links and
junctions when reading or writing responses. Cache directories and existing files
must have trusted ownership and no untrusted write access. Newly cached responses are
created with private permissions and published atomically. Trusted legacy HTTP cache
files may retain read-only access grants; credential files still require private
permissions. If an open cache reader prevents replacement, the downloaded response is
returned and the cache-write failure is logged.

URL path segments are not required to be valid local filenames. URL-derived cache
filenames that are not safe file components are hashed without changing the request
URL. Cache categories and explicitly supplied filesystem components remain strictly
validated.

HTTP download diagnostics and source-location hints omit URL user information,
query strings and fragments without changing the URLs used for requests. HTTP
failures retain the status/error classification rather than raw response or inner
exception text. CLI configuration traces include only language and generation flags;
command exception telemetry records the exception type, not its message or stack.
The interactive device-code instruction is unchanged.

Logout does not scan project logs, clear VS Code/terminal history, retract exported
telemetry or remove OS/runtime crash dumps. Existing logs created by older versions
may contain sensitive values; review such artifacts through your approved handling
process and revoke any exposed credentials. These diagnostic changes do not attest
to host-managed log or crash-dump retention.

## Data retained after logout

Logout removes Kiota's local GitHub credentials and disposable temporary responses
and rollback snapshots. It does not delete project inputs or deliverables merely
because they were obtained while signed in.

| Retained data | Why it is preserved | Sensitivity to consider |
| -- | -- | -- |
| `.kiota/workspace.json` and `.kiota/apimanifest.json` | Record client/plugin definitions, API dependencies and generation settings needed to continue maintaining the project. Deleting them would remove project configuration rather than just sign out. | May contain proprietary API metadata, paths and source/deployment URLs. URLs can contain access credentials. |
| `kiota-lock.json` in an output directory | Records the description location/hash and generation options used to update an existing client. | May contain proprietary generation metadata and credential-bearing description URLs. |
| `.kiota/documents/<consumer>/openapi.<extension>` | Saved description inputs are reused by applicable workspace operations. They are project material, distinct from the temporary HTTP response cache. | Full descriptions can contain proprietary schemas, endpoint details, examples or sensitive values supplied in the source. |
| Explicitly downloaded descriptions and other user-selected input files | These are files the user chose to keep or supplied as inputs. Logout must not act as a project-file deletion command. | Retain the sensitivity of the original content, including any embedded credentials. |
| Generated source and other generation output | These are deliverables used by the consuming application and may include user changes. Removing them could destroy work or break the application. | Can retain schema-derived names, URLs, defaults or examples; generation does not establish that the output is nonsensitive. |
| Existing project logs, VS Code/terminal history, exported telemetry and host crash dumps | These have separate project/host retention lifecycles and are not all owned or controllable by the logout command. Logout does not scan for or delete them. | Older diagnostics or host capture may contain secrets; use approved handling and revoke exposed credentials where necessary. |

Logout sets no expiry for the retained project files and does not add encryption
or change their permissions. Retention is for continued project use, not a guarantee
that every subsequent operation works offline or that the content is safe to share.
Protect retained material with appropriate filesystem/repository access controls
and encryption where required, avoid embedding credentials in URLs or source files,
and remove material through its normal project or host lifecycle when no longer
needed. Signing out does not withdraw access to copies already downloaded or
generated.

## Historical diagnostics and crash artifacts

Kiota maintainers are responsible for preventing sensitive diagnostic emission,
identifying affected versions and providing remediation guidance. Assigning custody
of an artifact to a host or project owner does not transfer that product responsibility
or establish that historical artifacts contain no authentication material.

| Area | Responsible role | Responsibility |
| -- | -- | -- |
| Kiota diagnostic generation | Kiota maintainers | Prevent sensitive emission, maintain regression coverage and coordinate guidance and response for affected versions. |
| Existing project logs and VS Code/terminal history | Project/workstation administrator | Control access, retention and approved disposal of local copies, using Kiota's affected-version and handling guidance. |
| Kiota-managed telemetry destinations | Kiota Engineering Team | Own destination inventory, access controls, retention, incident response and authorized deletion/purge decisions, including downstream copies. Custom destination operators are responsible for their own backends. |
| OS/.NET/VS Code crash dumps and CI artifacts | Host/CI administrator | Control capture, storage, access, retention and approved disposal. Kiota maintainers remain responsible for any product-controlled capture or upload. |
| Copies received for support or incident investigation | Receiving support/security team | Use approved restricted transfer and storage, minimize copies and apply investigation retention and disposal requirements. |

For suspected historical exposure, restrict access and further sharing, engage the
applicable security-response process, and revoke or rotate affected credentials with
the credential owner/provider when indicated. Preserve only authorized evidence
needed for investigation or retention obligations; dispose of other copies through
approved procedures, including downstream exports or support copies where applicable.
Do not post raw logs, dumps or credentials in public issues. Local logout alone does
not invalidate credentials exposed in an earlier artifact.

Crash dumps can contain process-memory secrets even when log messages are redacted.
The responsibility model and handling guidance are not proof of effective host or
backend controls: access, retention, capture settings and historical remediation
still need confirmation from the responsible operators. Logout does not automatically
perform this investigation, erase these artifacts or retract exported copies.

## Parameters

| Parameters | Required | Example | Description | Telemetry |
| -- | -- | -- | -- | -- |
| `search-provider` | Yes | github | The search provided to login with. | Yes |
| `--log-level \| --ll` | No | Critical | The log level to use when logging messages to the main output. Options available: Critical, Debug, Error, Information, None, Trace & Warning. Defaults to `Warning`. | Yes |

## Usage

```bash
kiota logout github
```