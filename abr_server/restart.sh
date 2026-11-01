#! /bin/bash

nginx -s reload
sh daphne.sh > daphne.log 2>&1 &

