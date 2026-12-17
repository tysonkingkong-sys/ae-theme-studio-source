#!/bin/bash
# For when macOS says AE Theme Studio is damaged or will not open it: signs this copy for this Mac only.
cd "$(dirname "$0")" || exit 1
if codesign --force --deep -s - "AE Theme Studio.app"; then
    echo ">>> Done. Open AE Theme Studio again."
else
    echo ">>> That did not work. Please send a picture of this window."
fi
read -r -p "Press Return to close this window."
