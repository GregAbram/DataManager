#! /bin/bash

if test $# -gt 0 ; then
  MEDIA=`realpath $1`
  shift
else
  MEDIA=`realpath /Volumes/ExtremeSSD/SculptingVis/media`
fi

if test $# -gt 0 ; then
  action=$*
else
  action="sh /usr/local/abr/start.sh"
fi

docker run -p 8000:8000 \
  -v $MEDIA:/media \
  -it gregabram/abr_server $action



