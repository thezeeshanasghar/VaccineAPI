#!/bin/sh
# The keys the API signs with, kept in the server's .env and passed on by docker-compose.yml:
#   AUTH_TOKEN_SECRET   every app's login. Without a fixed key each deploy signs everyone out.
#   LINK_LOGIN_SECRET   the one-tap sign-in links sent to parents and assistants.
#
#   sh login_key.sh ensure [.env]   before a deploy: create a missing key once; a key that is already there is never changed
#   sh login_key.sh check           after a deploy: fail unless the running API really has both
#
# Keys are never printed. To sign EVERYONE out (or to cancel every link already sent) on purpose,
# delete that line from .env and deploy.
set -eu

# Same rule as SigningKeys.IsGood: 32+ characters and not a CHANGE_ME placeholder.
good() {
    [ "${#1}" -ge 32 ] || return 1
    case "$1" in *[Cc][Hh][Aa][Nn][Gg][Ee]_[Mm][Ee]*) return 1 ;; esac
    return 0
}

# read_key NAME FILE. The last line wins in docker-compose, so read that one.
read_key() {
    [ -f "$2" ] || return 0
    sed -n "s/^[[:space:]]*$1[[:space:]]*=//p" "$2" | tail -n 1 | tr -d "\"' \t\r\n"
}

ensure() {
    if good "$(read_key "$1" "$2")"; then
        echo "$1: already set, kept"
        return 0
    fi
    # Only ever append: the rest of .env (database login) must not be rewritten.
    if [ -s "$2" ] && [ -n "$(tail -c 1 "$2")" ]; then printf '\n' >> "$2"; fi
    printf '%s=%s\n' "$1" "$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')" >> "$2"
    if ! good "$(read_key "$1" "$2")"; then
        echo "$1: could not be saved in $2" >&2
        exit 1
    fi
    echo "$1: created"
}

check() {
    if ! good "$(docker-compose exec -T api printenv "$1" | tr -d '\r\n')"; then
        echo "$1: the running API has no fixed key" >&2
        exit 1
    fi
    echo "$1: the running API has a fixed key"
}

case "${1:-}" in
ensure)
    umask 077
    ensure AUTH_TOKEN_SECRET "${2:-.env}"
    ensure LINK_LOGIN_SECRET "${2:-.env}"
    ;;
check)
    check AuthTokenSecret
    check LinkLoginSecret
    ;;
*)
    echo "usage: sh login_key.sh ensure [.env] | check" >&2
    exit 2
    ;;
esac
