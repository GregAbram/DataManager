#! /bin/bash

if test $# == 1 ; then
  MEDIA=`realpath $1`
else
  MEDIA=`realpath ~/SVis/Media`
fi

docker run -p 2222:22 -p 8000:8000 \
  --mount type=bind,source=$MEDIA,target=/media \
  -t api



