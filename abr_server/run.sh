#! /bin/bash

if test $# -gt 0 ; then
  MEDIA=`realpath $1`
  shift
else
  MEDIA=`realpath ${HOME}/Projects/ABR/Media`
fi

if test $# -gt 0 ; then
  action=$*
else
  action="bash /usr/local/abr/start.sh"
fi

docker run -p 8000:8000 -p 8001:8001 \
  -v $MEDIA:/media \
  -v `pwd`:/usr/local/abr \
  -it gui $action





