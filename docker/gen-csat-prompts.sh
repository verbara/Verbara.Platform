#!/bin/sh
# Synthesizes the voice CSAT prompt `csat/rate` for every language Platform's Asterisk image ships.
# Platform plays `sound:csat/rate` over ARI with `lang` set from the contact's locale (en-US -> en,
# es-419 -> es, pt-BR -> pt, anything else -> en), so each language directory needs its own file.
# Synthesis: Piper text-to-speech (piper-tts, GPL-3.0-or-later), one pinned voice model per language,
# at the model's defaults. Runs only in the build stage of Dockerfile.asterisk; the final image gets the
# files, not the synthesizer. Replacing the recordings: docs/operations/csat-runbook.md.
#
# Usage: gen-csat-prompts.sh <sounds-root> <models-dir>
#   writes <sounds-root>/<lang>/csat/rate.{sln16,ulaw,alaw}; reads <models-dir>/<model>.onnx(.json);
#   needs `piper` and `sox` on PATH.
set -eu

root="${1:?usage: gen-csat-prompts.sh <sounds-root> <models-dir>}"
models="${2:?usage: gen-csat-prompts.sh <sounds-root> <models-dir>}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# lang|Piper voice model|text
while IFS='|' read -r lang model text; do
    [ -n "$lang" ] || continue
    out="$root/$lang/csat"
    mkdir -p "$out"
    printf '%s\n' "$text" | piper -m "$models/$model.onnx" -f "$work/$lang.wav"
    # Peak-normalize to -3 dBFS, then write the three formats Asterisk picks from by the channel's codec.
    sox "$work/$lang.wav" -r 16000 -c 1 -b 16 -e signed-integer -t raw "$out/rate.sln16" gain -n -3
    sox "$work/$lang.wav" -r 8000 -c 1 -e u-law -t raw "$out/rate.ulaw" gain -n -3
    sox "$work/$lang.wav" -r 8000 -c 1 -e a-law -t raw "$out/rate.alaw" gain -n -3
    for f in "$out"/rate.*; do
        [ -s "$f" ] || { echo "gen-csat-prompts: empty $f" >&2; exit 1; }
    done
done <<'EOF'
en|en_US-joe-medium|Thank you for your call. Please rate our service from 1 to 5 on your keypad, where 5 is excellent.
es|es_ES-davefx-medium|Gracias por su llamada. Por favor, califique nuestro servicio del 1 al 5 con su teclado, donde 5 es excelente.
pt|pt_BR-cadu-medium|Obrigado pela sua ligação. Por favor, avalie o nosso atendimento de 1 a 5 no seu teclado, sendo 5 excelente.
EOF
