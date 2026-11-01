#! /bin/bash

##python3 manage.py makemigrations
##python3 manage.py migrate
##echo 'yes' | python3 manage.py collectstatic

if test 1 == 1 ; then
   echo DEVELOPMENT SERVER
   cd /usr/local/abr_server
   python3 manage.py runserver 0.0.0.0:8000
else
   echo NGINX
   cp mime.types nginx.conf /etc/nginx
   cp abr-nginx.conf /etc/nginx/modules-enabled
   nginx
   sh daphne.sh > daphne.log 2>&1 
fi

