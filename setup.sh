python3 manage.py makemigrations
python3 manage.py migrate
echo 'yes' | python3 manage.py collectstatic
