#!/bin/sh

# Use only shell builtins. Never dispatch to another Git on PATH.
show_guide () {
	printf '%s\n' \
		'FastGit @VERSION@' \
		'Manual updates only. No online version check was made.' \
		'Nothing was downloaded or installed.' \
		'Read the release notes and download the installer here' \
		'https://github.com/jiangxiaoxu/FastGit/releases/latest' \
		'Verify the SHA-256 hash of the FastGit installer.' \
		'For a registered FastGit installation on the same Git for Windows base,' \
		'choose Hot update in the installer or run it with /HOTUPDATE.' \
		'Use full setup to change the Git base or installation options.'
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
