#!/bin/sh
set -e

code_changes=$(git diff --cached --no-renames --name-only -- \
    src/ tests/ scripts/ .github/workflows/ build-installer.bat \
    ':(glob)*.props' ':(glob)*.targets' ':(glob)*.sln' global.json \
    ':(exclude,glob)**/*.md')

if [ -z "$code_changes" ]; then
    exit 0
fi

progress_change=$(git diff --cached --no-renames --name-only --diff-filter=AM -- PROGRESS.md)
if [ -n "$progress_change" ] && git cat-file -e :PROGRESS.md; then
    exit 0
fi

printf '%s\n' 'Update PROGRESS.md with the change and verification, then stage it with the code.' >&2
exit 1
