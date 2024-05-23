#! /bin/bash
if test $# != 1 ; then
  echo need a media directory as an argument
  exit 0
fi
MEDIA=`realpath $1`
apptainer run --bind $MEDIA:/media abr_server.sif /usr/local/abr/start.sh
