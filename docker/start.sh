#! /bin/bash

mkdir -p /var/log/api/api.log
mkdir -p /var/log/api/django.log

echo START `date` | tee -a /var/log/api/api.log
service ssh start 2>&1 | tee -a /var/log/api/api.log

cd /abr_server
cp abr_server/settings.py.docker abr_server/settings.py

python3 manage.py migrate >> /var/log/api/django.log 2>&1
echo "migrate done" | tee -a /var/log/api/svis.log

echo 'yes' | python3 manage.py collectstatic >> /var/log/api/django.log 2>&1
echo "collectstatic done" | tee -a /var/log/svis/svis.log

python3 manage.py runserver 0.0.0.0:8000


