#!/bin/sh

# Use only shell builtins. Never dispatch to another Git on PATH.
show_guide () {
	printf '%s\n' \
		'FastGit @VERSION@' \
		'Manual updates only. No online version check was made.' \
		'Nothing was downloaded or installed.' \
		'Read the release notes in the private repository:' \
		'https://github.com/jiangxiaoxu/FastGit' \
		'Verify the SHA-256 hash of the new FastGit package.' \
		'Run the FastGit installer or extract the portable ZIP' \
		'over your existing portable directory.'
}

case "$#:${1-}" in
0:|1:-h|1:--help)
	show_guide
	;;
*)
	printf '%s\n' 'error: unsupported update arguments' >&2
	show_guide >&2
	exit 129
	;;
esac
