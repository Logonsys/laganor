#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

repository_root="$(git rev-parse --show-toplevel)"
cd "$repository_root"

banned_words_file=".github/scripts/banned-words.txt"
copyright_sign=$'\xc2\xa9'
violations=0

search() {
  local output status=0
  output="$(git grep --no-color "$@")" || status=$?
  if (( status > 1 )); then
    echo "git grep failed with exit code $status" >&2
    exit 2
  fi
  printf '%s' "$output"
}

report() {
  local rule="$1" matches="$2"
  if [[ -n "$matches" ]]; then
    printf '::error::%s\n%s\n\n' "$rule" "$matches"
    violations=$((violations + 1))
  else
    printf 'ok: %s\n' "$rule"
  fi
}

comment_matches="$(search -n -F -e '//' -e '/*' -- '*.cs')"
report "C# files must not contain '//' or '/*'" "$comment_matches"

web_sources=('src/Laganor.Web/*.ts' 'src/Laganor.Web/*.svelte' 'src/Laganor.Web/*.css' 'src/Laganor.Web/*.js' 'src/Laganor.Web/*.mjs' 'src/Laganor.Web/*.html')
web_comment_matches="$(search -n -F -e '//' -e '/*' -e '<!--' -- "${web_sources[@]}")"
report "Web console sources (TypeScript, Svelte, CSS, JavaScript, HTML) must not contain '//', '/*' or '<!--'" "$web_comment_matches"

turkish_messages="src/Laganor.Web/src/i18n/tr.json"
non_ascii_matches="$(search -n -I -P '[^\x00-\x7F]' -- . ':(exclude)*.tr.resx' ':(exclude)Directory.Build.props' ":(exclude)$turkish_messages")"
report "Files must be ASCII only (except *.tr.resx, $turkish_messages and Directory.Build.props)" "$non_ascii_matches"

props_non_ascii="$(search -h -o -I -P '[^\x00-\x7F]+' -- Directory.Build.props)"
props_matches=""
if [[ -n "$props_non_ascii" && "$props_non_ascii" != "$copyright_sign" ]]; then
  props_matches="$(search -n -I -P '[^\x00-\x7F]' -- Directory.Build.props)"
fi
report "Directory.Build.props may contain a single copyright sign and no other non-ASCII bytes" "$props_matches"

clock_matches="$(search -n -F -e 'DateTime.Now' -e 'DateTime.UtcNow' -e 'DateTimeOffset.Now' -e 'DateTimeOffset.UtcNow' -- src)"
report "Files under src must not use DateTime.Now, DateTime.UtcNow, DateTimeOffset.Now or DateTimeOffset.UtcNow" "$clock_matches"

banned_word_patterns=()
if [[ -f "$banned_words_file" ]]; then
  while IFS= read -r word || [[ -n "$word" ]]; do
    word="${word%$'\r'}"
    word="${word#"${word%%[![:space:]]*}"}"
    word="${word%"${word##*[![:space:]]}"}"
    if [[ -n "$word" ]]; then
      banned_word_patterns+=(-e "$word")
    fi
  done < "$banned_words_file"
fi

if (( ${#banned_word_patterns[@]} == 0 )); then
  printf 'skipped: no banned words listed in %s\n' "$banned_words_file"
else
  banned_word_matches="$(search -n -i -I -F "${banned_word_patterns[@]}" -- . ":(exclude)$banned_words_file")"
  report "Files must not contain banned words listed in $banned_words_file" "$banned_word_matches"
fi

if (( violations > 0 )); then
  printf '%d repository rule(s) violated\n' "$violations"
  exit 1
fi

echo "All repository rules passed"
