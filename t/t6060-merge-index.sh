#!/bin/sh

test_description='basic git merge-index / git-merge-one-file tests'

. ./test-lib.sh

test_expect_success 'setup diverging branches' '
	test_write_lines 1 2 3 4 5 6 7 8 9 10 >file &&
	git add file &&
	git commit -m base &&
	git tag base &&
	sed s/2/two/ <file >tmp &&
	mv tmp file &&
	git commit -a -m two &&
	git tag two &&
	git checkout -b other HEAD^ &&
	sed s/10/ten/ <file >tmp &&
	mv tmp file &&
	git commit -a -m ten &&
	git tag ten
'

cat >expect-merged <<'EOF'
1
two
3
4
5
6
7
8
9
ten
EOF

test_expect_success 'read-tree does not resolve content merge' '
	git read-tree -i -m base ten two &&
	echo file >expect &&
	git diff-files --name-only --diff-filter=U >unmerged &&
	test_cmp expect unmerged
'

test_expect_success 'git merge-index git-merge-one-file resolves' '
	git merge-index git-merge-one-file -a &&
	git diff-files --name-only --diff-filter=U >unmerged &&
	test_must_be_empty unmerged &&
	test_cmp expect-merged file &&
	git cat-file blob :file >file-index &&
	test_cmp expect-merged file-index
'

test_expect_success 'setup bare merge' '
	git clone --bare . bare.git &&
	(cd bare.git &&
	 GIT_INDEX_FILE=$PWD/merge.index &&
	 export GIT_INDEX_FILE &&
	 git read-tree -i -m base ten two
	)
'

test_expect_success 'merge-one-file fails without a work tree' '
	(cd bare.git &&
	 GIT_INDEX_FILE=$PWD/merge.index &&
	 export GIT_INDEX_FILE &&
	 test_must_fail git merge-index git-merge-one-file -a
	)
'

test_expect_success 'merge-one-file respects GIT_WORK_TREE' '
	(cd bare.git &&
	 mkdir work &&
	 GIT_WORK_TREE=$PWD/work &&
	 export GIT_WORK_TREE &&
	 GIT_INDEX_FILE=$PWD/merge.index &&
	 export GIT_INDEX_FILE &&
	 git merge-index git-merge-one-file -a &&
	 git cat-file blob :file >work/file-index
	) &&
	test_cmp expect-merged bare.git/work/file &&
	test_cmp expect-merged bare.git/work/file-index
'

test_expect_success 'merge-one-file respects core.worktree' '
	mkdir subdir &&
	git clone . subdir/child &&
	(cd subdir &&
	 GIT_DIR=$PWD/child/.git &&
	 export GIT_DIR &&
	 git config core.worktree "$PWD/child" &&
	 git read-tree -i -m base ten two &&
	 git merge-index git-merge-one-file -a &&
	 git cat-file blob :file >file-index
	) &&
	test_cmp expect-merged subdir/child/file &&
	test_cmp expect-merged subdir/file-index
'

test_expect_success 'merge-one-file leaves an untracked directory intact' '
	git init obstruction &&
	(
		cd obstruction &&
		oid=$(echo incoming | git hash-object -w --stdin) &&
		mkdir -p new/sub &&
		echo local >expect &&
		cp expect new/sub/file &&
		test_must_fail git merge-one-file "" "" "$oid" new "" "" 100644 &&
		test_cmp expect new/sub/file &&
		git ls-files -- new >actual &&
		test_must_be_empty actual
	)
'

test_expect_success 'merge-one-file protects files created after checking' '
	git init late &&
	(
		cd late &&
		oid=$(echo incoming | git hash-object -w --stdin) &&
		echo local >expect &&
		write_script .git/hooks/post-index-change <<-\EOF &&
		if ! test -e new
		then
			cp expect new
		fi
		EOF
		test_must_fail git merge-one-file "" "" "$oid" new "" "" 100644 &&
		test_cmp expect new
	)
'

test_expect_success 'merge-one-file keeps an existing gitlink directory' '
	oid=$(git rev-parse HEAD) &&
	git init super &&
	(
		cd super &&
		git init sub &&
		test_commit -C sub inner &&
		git -C sub rev-parse HEAD >before &&
		git merge-one-file "" "" "$oid" sub "" "" 160000 &&
		test "$oid" = "$(git rev-parse :sub)" &&
		git -C sub rev-parse HEAD >after &&
		test_cmp before after &&
		test_path_is_file sub/inner.t
	)
'

test_expect_success SYMLINKS 'merge-one-file protects a dangling link' '
	git init dangling &&
	(
		cd dangling &&
		oid=$(echo incoming | git hash-object -w --stdin) &&
		ln -s missing new &&
		test_must_fail git merge-one-file "" "" "$oid" new "" "" 100644 &&
		test -h new &&
		test "$(test_readlink new)" = missing &&
		git ls-files -- new >actual &&
		test_must_be_empty actual
	)
'

test_done
