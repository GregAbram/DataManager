#! /bin/bash
# Starts abr_server in Docker, running the code in this folder (see README.md).
# Run from this folder:
#
#   ./run.sh [media folder] [image]
#
# The media folder is the store the DataManager serves (default ../media); the
# image defaults to the published one, gregabram/abr_server. Stop it with
# docker rm -f abr.

MEDIA=$(cd "${1:-../media}" && pwd) || exit 1
IMAGE=${2:-gregabram/abr_server}

docker run -d --name abr -p 8000:8000 \
  -v "$(pwd):/usr/local/abr_server" \
  -v "$MEDIA:/media" \
  "$IMAGE"
