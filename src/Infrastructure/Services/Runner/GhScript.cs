namespace PKS.Infrastructure.Services.Runner;

/// <summary>
/// A small <c>gh</c> that is found before the real one in a job's container. <c>gh</c> does not use
/// git's credential helper, so this asks the runner for a key to one repository and starts the real
/// <c>gh</c> with it. It asks every time, so the key is never older than the command that uses it.
/// </summary>
/// <remarks>
/// Without a key it says why and starts the real <c>gh</c> anyway, which then does what it does without
/// a login. A <c>gh</c> that somebody signed in themselves is left alone.
/// </remarks>
internal static class GhScript
{
    /// <summary>In the script's second line, so that it can be told from a real <c>gh</c>.</summary>
    internal const string Marker = "pks-gh-with-a-key-from-the-runner";

    private const string OnPath = "/usr/local/bin";
    private const string Aside = "/usr/local/lib/pks";

    public static string For(string? jobToken, string socketPath = GitCredentialHelperScript.SocketPath, string aside = Aside) =>
        $$"""
        #!/bin/sh
        # {{Marker}}
        REAL=
        if [ -x "{{aside}}/gh" ]; then
          REAL="{{aside}}/gh"
        else
          OLD_IFS=$IFS; IFS=:
          for d in $PATH; do
            if [ -f "$d/gh" ] && [ -x "$d/gh" ] && ! head -n 2 "$d/gh" 2>/dev/null | grep -q {{Marker}}; then REAL="$d/gh"; break; fi
          done
          IFS=$OLD_IFS
        fi
        if [ -z "$REAL" ]; then echo "gh is not installed in this container." >&2; exit 127; fi

        [ -n "$GH_TOKEN$GITHUB_TOKEN" ] && exec "$REAL" "$@"
        case "$GH_HOST" in ""|github.com) ;; *) exec "$REAL" "$@" ;; esac
        case "$1" in ""|-h|--help|--version|version|help|auth|completion|config|alias|extension) exec "$REAL" "$@" ;; esac

        WANTED=$GH_REPO
        NEXT=
        for a in "$@"; do
          if [ -n "$NEXT" ]; then WANTED=$a; NEXT=; continue; fi
          case "$a" in
            --help) exec "$REAL" "$@" ;;
            --) break ;;
            -R|--repo) NEXT=1 ;;
            --repo=*) WANTED=${a#--repo=} ;;
            -R*) WANTED=${a#-R} ;;
          esac
        done
        "$REAL" auth token >/dev/null 2>&1 && exec "$REAL" "$@"

        NAME='([A-Za-z0-9._-]+/[A-Za-z0-9._-]+)/*$'
        if [ -n "$WANTED" ]; then
          REPO=$(printf '%s\n' "$WANTED" | sed -n -E "s#^((https?|ssh)://)?([^/@]*@)?(github\.com[:/])?$NAME#\5#p")
          if [ -z "$REPO" ]; then echo "pks: $WANTED is not a repository on GitHub." >&2; exec "$REAL" "$@"; fi
        else
          REPO=$(git remote get-url origin 2>/dev/null | sed -n -E "s#^((https?|ssh)://)?([^/@]*@)?github\.com[:/]$NAME#\4#p")
        fi
        REPO=${REPO%.git}

        ANSWER=$(
        {{GitCredentialHelperScript.TokenPreamble(jobToken)}}
        curl -s --max-time 60 "$@" --unix-socket "{{socketPath}}" -w '\n%{http_code}' "http://localhost/gh-credential?repo=$REPO" 2>/dev/null
        )
        STATUS=$(printf '%s\n' "$ANSWER" | tail -n 1)
        ANSWER=$(printf '%s\n' "$ANSWER" | sed '$d')
        if [ "$STATUS" = 200 ] && [ -n "$ANSWER" ]; then
          GH_TOKEN=$ANSWER; export GH_TOKEN
        else
          echo "pks: gh has no login here. ${ANSWER:-The runner could not be asked.}" >&2
        fi
        exec "$REAL" "$@"

        """.ReplaceLineEndings("\n");

    /// <summary>
    /// Puts it in the container, as root, again for every job. A <c>gh</c> that is already in its place
    /// is moved aside first and is the one it starts.
    /// </summary>
    /// <param name="always">
    /// Also where there is no <c>gh</c> yet, so that one that is installed later in the job has a login too.
    /// </param>
    public static string InstallCommandFor(
        string? jobToken, string? owner, bool always, string socketPath = GitCredentialHelperScript.SocketPath, string onPath = OnPath, string aside = Aside)
    {
        GitCredentialHelperScript.CheckUser(owner);
        var finish = string.IsNullOrWhiteSpace(owner) ? "chmod 755 \"$GH\"" : $"chown {owner} \"$GH\" && chmod 700 \"$GH\"";
        return $$"""
            GH="{{onPath}}/gh"; ASIDE="{{aside}}/gh"
            mkdir -p "{{onPath}}" "{{aside}}" || exit 1
            if [ -e "$GH" ] || [ -L "$GH" ]; then
              if head -n 2 "$GH" 2>/dev/null | grep -q {{Marker}}; then rm -f "$GH" || exit 1
              elif [ -L "$GH" ]; then
                T=$(readlink -f "$GH"); rm -f "$ASIDE" "$GH" || exit 1
                [ -z "$T" ] || ln -s "$T" "$ASIDE" || exit 1
              else mv -f "$GH" "$ASIDE" || exit 1
              fi
            fi
            if {{(always ? "true" : "[ -x \"$ASIDE\" ] || command -v gh >/dev/null 2>&1")}}; then
              echo {{GitCredentialHelperScript.Encode(For(jobToken, socketPath, aside))}} | base64 -d > "$GH" && {{finish}}
            fi
            """.ReplaceLineEndings("\n");
    }
}
