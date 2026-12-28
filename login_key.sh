#!/bin/sh
# The key that signs every app's login (AUTH_TOKEN_SECRET in the server's .env, read by docker-compose.yml).
# Without a fixed key the API makes a random one at each start, and every deploy signs everyone out.
#
#   sh login_key.sh ensure [.env]   before a deploy: create the key once; a key that is already there is never changed
#   sh login_key.sh check           after a deploy: fail unless the running API really has it
#
# The key is never printed. To sign EVERYONE out on purpose, delete the line from .env and deploy.
set -eu

NAME=AUTH_TOKEN_SECRET

# Same rule as AuthContext.Configure: 32+ characters and not a CHANGE_ME placeholder.
good() {
    [ "${#1}" -ge 32 ] || return 1
    case "$1" in *[Cc][Hh][Aa][Nn][Gg][Ee]_[Mm][Ee]*) return 1 ;; esac
    return 0
}

# The last line wins in docker-compose, so read that one.
read_key() {
    [ -f "$1" ] || return 0
    sed -n "s/^[[:space:]]*$NAME[[:space:]]*=//p" "$1" | tail -n 1 | tr -d "\"' \t\r\n"
}

case "${1:-}" in
ensure)
    file="${2:-.env}"
    if good "$(read_key "$file")"; then
        echo "login key: already set, kept"
        exit 0
    fi
    umask 077
    # Only ever append: the rest of .env (database login) must not be rewritten.
    if [ -s "$file" ] && [ -n "$(tail -c 1 "$file")" ]; then printf '\n' >> "$file"; fi
    printf '%s=%s\n' "$NAME" "$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')" >> "$file"
    if ! good "$(read_key "$file")"; then
        echo "login key: could not be saved in $file" >&2
        exit 1
    fi
    echo "login key: created"
    ;;
check)
    if ! good "$(docker-compose exec -T api printenv AuthTokenSecret | tr -d '\r\n')"; then
        echo "login key: the running API has no fixed key; the next deploy will sign everyone out" >&2
        exit 1
    fi
    echo "login key: the running API has a fixed key"
    ;;
*)
    echo "usage: sh login_key.sh ensure [.env] | check" >&2
    exit 2
    ;;
esac
