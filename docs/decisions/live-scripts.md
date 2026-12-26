# Live sharing of C# scripts (#1143)

Date: 2026-12-26
Status: Accepted by the repository owner on 2026-12-26: a teammate's script is added only after the user takes it.

## Trade-off

A script compiles into the Editor of whoever has it and runs there with that user's rights, for example from `[InitializeOnLoad]`. Before this, scripts came only with a Project Baseline, whose Publish the Host reviews and whose first Activation the Guest confirms. Sending them live saves a new Baseline for each edit. It also means that code can arrive from any member of the Session, at any time.

Writing them without asking was rejected. So was leaving them to the Baseline, because objects and Prefabs that use a new script are shared at once and stay incomplete without it.

## Who could do harm, and what stops it

| Threat | What stops it | What is left |
| --- | --- | --- |
| A member, or someone with a member's access code, sends harmful code | Nothing is downloaded or written before the user presses **Get scripts**. The list names each file and its sender, and **View code** shows what it says, from memory only. | Whether the user looks, and can tell. |
| Harmless code is taken, then replaced | Taking counts for the exact SHA-256, `.meta` and path on the list. A later version is offered again. | None known. |
| Code travels as another kind of file | The Coordinator and the receiving Editor both decide by the extension. A media file cannot become code by a move, an importer of the Project's own is refused, and `.inputactions` that writes a script is refused. | Any file that Unity later learns to compile. |
| A member uses another name | `by` is the name of the sending connection, never of the message. | Names are chosen by users, as everywhere in a Session. |
| An older Editor would write it without asking | Scripts go only to connections that negotiated `supportsAssetScripts`. | None known. |
| Code reads as something else than it does | The view marks characters that do not show or that turn the text around them, breaks long lines instead of hiding their end, and never reads tags as formatting. | Letters of different alphabets that look alike. |
| A path leads outside the Project | The rules of every shared file: below `Assets`, no links, no other kind of file under the same GUID. | None known. |

`.dll` files are not shared live: nobody can read what they do.

A Unity package that someone installs, updates or removes is named to the others with its version and who did it. Nothing is installed before the user presses **Do the same here**, and Unity then gets it from the registries that their own Project trusts. No address, file or folder is ever passed on, so a teammate cannot choose where code comes from. What is left is a harmful package with a trustworthy name in such a registry, as with every use of the Package Manager.

## Limits

- **View code** shows files up to 1 MB. For a script the user has already, it marks lines that their file does not have, and not those that were taken out.
- A new script whose place another file has here waits until that file has another name, because the same class twice does not compile.
- A script that a teammate moved is listed too, and moves only when the user takes it: another place can be another assembly. A deleted one is listed for teammates, who decide about their own.
- A script is sent once the sender's Project compiles. It can still need a `.dll`, or a package that a teammate did not install yet.
- Unity and two-PC evidence: see the changelog entry.
