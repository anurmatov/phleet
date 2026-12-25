#!/bin/bash
# Install the GitHub helpers. Only the outbound proxy can resolve a placeholder.
set -eu

GH_BIN=$(command -v gh)
GH_REAL="${GH_BIN%/*}/gh-real"
if [ ! -f "$GH_REAL" ]; then
    mv "$GH_BIN" "$GH_REAL"
    cat > "$GH_BIN" << 'GHWRAPPER'
#!/bin/bash
# Installed by gh-auth.sh on first startup. Real gh binary is at gh-real in the same directory.

REPO=""
PREV=""
for arg in "$@"; do
    if [ "$PREV" = "--repo" ] || [ "$PREV" = "-R" ]; then
        REPO="$arg"
        break
    fi
    case "$arg" in
        --) break ;;
        --repo=*) REPO="${arg#--repo=}"; break ;;
        -R?*) REPO="${arg#-R}"; break ;;
    esac
    PREV="$arg"
done

# Inspect a copy of argv; the original arguments always reach gh-real unchanged.
if [ -z "$REPO" ] && [ "${1:-}" = "api" ]; then
    API_ARGS=("$@")
    ENDPOINT=""
    for ((i = 1; i < ${#API_ARGS[@]}; i++)); do
        arg="${API_ARGS[i]}"
        case "$arg" in
            --)
                ENDPOINT="${API_ARGS[i+1]:-}"
                break
                ;;
            --*)
                flag="${arg%%=*}"
                case "$flag" in
                    --method|--header|--raw-field|--field|--jq|--template|--preview|--input|--hostname|--cache)
                        # Without '=', the next argument is this flag's value.
                        [[ "$arg" = *=* ]] || ((i++))
                        ;;
                    --include|--paginate|--silent|--slurp|--verbose|--allow-escape-sequences|--help) ;;
                    *) break ;;
                esac
                ;;
            -?*)
                cluster="${arg:1}"
                UNKNOWN_FLAG=0
                for ((j = 0; j < ${#cluster}; j++)); do
                    case "${cluster:j:1}" in
                        i|h) ;;
                        X|H|f|F|q|t|p)
                            # Remaining letters are an attached value, not flags.
                            if ((j + 1 == ${#cluster})); then ((i++)); fi
                            break
                            ;;
                        *) UNKNOWN_FLAG=1; break ;;
                    esac
                done
                [ "$UNKNOWN_FLAG" -eq 0 ] || break
                ;;
            *) ENDPOINT="$arg"; break ;;
        esac
    done
    ENDPOINT="${ENDPOINT#https://api.github.com/}"
    ENDPOINT="${ENDPOINT#/}"
    if [[ "$ENDPOINT" =~ ^repos/([^/]+)/([^/?#]+) ]]; then
        ENDPOINT_OWNER="${BASH_REMATCH[1]}"
        ENDPOINT_REPO="${BASH_REMATCH[2]}"
        if [[ "$ENDPOINT_OWNER" =~ ^[A-Za-z0-9-]{1,39}$ ]]; then
            REPO="$ENDPOINT_OWNER/$ENDPOINT_REPO"
        fi
    fi
fi

if [ -z "$REPO" ] && [ "${1:-}" != "api" ]; then
    CMD="${1:-} ${2:-}"
    AFTER_SEP=0
    SKIP_NEXT=0
    for arg in "$@"; do
        if [ "$AFTER_SEP" -eq 0 ]; then
            if [ "$SKIP_NEXT" -eq 1 ]; then
                case "$arg" in
                    --) SKIP_NEXT=0; AFTER_SEP=1; continue ;;
                    --*=*) SKIP_NEXT=0; continue ;;
                    --?*) continue ;;
                    -[!-]*) ;;
                    *) SKIP_NEXT=0; continue ;;
                esac
            fi
            case "$arg" in
                --) AFTER_SEP=1; continue ;;
                --*=*) continue ;;
                --comment)
                    [ "$CMD" = "pr review" ] || SKIP_NEXT=1
                    continue
                    ;;
                --web|--comments|--approve|--request-changes|--draft|--fill|--fill-first|--fill-verbose|--merge|--squash|--rebase|--auto|--delete-branch|--admin|--edit-last|--create-if-none|--watch|--exit-status|--log|--log-failed|--fail-fast|--required|--no-browser|--name-only|--patch|--force|--detach|--yes|--help|--verbose)
                    continue
                    ;;
                --?*) SKIP_NEXT=1; continue ;;
                -[!-]*)
                    cluster="${arg:1}"
                    for ((j = 0; j < ${#cluster}; j++)); do
                        ch="${cluster:j:1}"
                        case "$ch" in
                            w|d|h|v|y) continue ;;
                            c)
                                case "$CMD" in
                                    "pr view"|"issue view"|"pr review") continue ;;
                                esac
                                ;;
                            a|r)
                                [ "$CMD" = "pr review" ] && continue
                                ;;
                        esac
                        if ((j + 1 == ${#cluster})); then
                            SKIP_NEXT=1
                        else
                            SKIP_NEXT=0
                        fi
                        break
                    done
                    continue
                    ;;
            esac
        fi
        if [[ "$arg" =~ ^https://github\.com/([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9_.-]{1,100})([/?#][^[:space:]]*)?$ ]]; then
            URL_OWNER="${BASH_REMATCH[1]}"
            URL_REPO="${BASH_REMATCH[2]%.git}"
            case "$(printf '%s' "$URL_OWNER" | LC_ALL=C tr 'A-Z' 'a-z')" in
                orgs|users|enterprises|settings|notifications|marketplace|topics|search|explore|features|login|signup|new|gists) ;;
                *)
                    if [ -n "$URL_REPO" ] && [ "$URL_REPO" != "." ] && [ "$URL_REPO" != ".." ]; then
                        REPO="$URL_OWNER/$URL_REPO"
                        break
                    fi
                    ;;
            esac
        fi
    done
fi

if [ -z "$REPO" ]; then
    REPO="${GH_REPO:-}"
fi
if [ -z "$REPO" ]; then
    REMOTE=$(git remote get-url origin 2>/dev/null || true)
    if [[ "$REMOTE" =~ github\.com[:/]([^/]+/[^/]+)/?$ ]]; then
        REPO="${BASH_REMATCH[1]%.git}"
    fi
fi

# GraphQL carries no repository in the URL. Supply the full name as a hint.
# The forwarder always checks project access and restricts the token to this repository.
PLACEHOLDER="${GH_TOKEN%%.*}"
case "$REPO" in
    https://github.com/*) REPO="${REPO#https://github.com/}" ;;
    http://github.com/*) REPO="${REPO#http://github.com/}" ;;
    github.com/*) REPO="${REPO#github.com/}" ;;
esac
REPO="${REPO%/}"
REPO="${REPO%.git}"
case "$REPO" in
    */.|*/..) REPO="" ;;
esac
if [[ ! "$PLACEHOLDER" =~ ^fleet_placeholder_[A-Za-z0-9_-]{43}$ ]]; then
    PLACEHOLDER=""
elif [[ "$REPO" =~ ^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}$ ]]; then
    PLACEHOLDER="$PLACEHOLDER.$REPO"
fi
exec env GH_TOKEN="$PLACEHOLDER" "$(dirname "$0")/gh-real" "$@"
GHWRAPPER
    chmod +x "$GH_BIN"
fi

# Git supplies the repository in its HTTPS request path.
cat > /tmp/.github-credential-helper.sh << 'HELPER'
#!/bin/bash
[ "${1:-}" = get ] || exit 0
while IFS='=' read -r key value; do
    case "$key" in
        protocol) protocol=$value ;;
        host) host=$value ;;
        '') break ;;
    esac
done
[[ "${protocol:-}" == https && "${host:-}" == github.com ]] || exit 0
placeholder="${GH_TOKEN%%.*}"
[[ "$placeholder" =~ ^fleet_placeholder_[A-Za-z0-9_-]{43}$ ]] || exit 1
printf 'username=x-access-token\npassword=%s\n' "$placeholder"
HELPER
chmod +x /tmp/.github-credential-helper.sh
git config --global credential.https://github.com.helper /tmp/.github-credential-helper.sh
