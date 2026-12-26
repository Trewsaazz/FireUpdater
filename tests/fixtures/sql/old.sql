-- names: none
-- For Firebird 1.5, whose isql wants one statement per line. Accents were stored without saying in which character set.
create domain money as numeric(15,2) default 0 check (value >= 0);
create domain flag as char(1) character set none;
create role readers;
create generator g_customer;
set generator g_customer to 77;
create generator g_big;
set generator g_big to 5000000000;
create exception no_stock 'No queda género';
create table "País" (id integer not null primary key, name varchar(30) not null unique);
create table customer (id integer not null, name varchar(40), country integer, balance money, is_active flag, born date, wakes time, changed timestamp, points smallint, big bigint, ratio double precision, small_ratio float, price decimal(9,3), note blob sub_type text, photo blob sub_type 0 segment size 100, code char(5) character set octets, plain varchar(20) character set none, title computed by (name || ' #' || id), constraint pk_customer primary key (id));
alter table customer add constraint fk_country foreign key (country) references "País" (id) on delete set null;
create descending index ix_balance on customer (balance);
create table log (id integer, text varchar(200));
create view active_customer (id, name) as select id, name from customer where is_active = 'T' with check option;
set term ^;
create trigger customer_bi for customer active before insert position 0 as begin if (new.id is null) then new.id = gen_id(g_customer, 1); end^
create trigger customer_au for customer active after update position 5 as begin insert into log values (new.id, 'cambió ' || new.name); end^
create procedure totals (minimum numeric(15,2)) returns (country varchar(30), total numeric(18,2)) as begin /* suma por año */ for select p.name, sum(c.balance) from customer c join "País" p on p.id = c.country where c.balance >= :minimum group by p.name into :country, :total do suspend; end^
create procedure refuse as begin exception no_stock; end^
set term ;^
grant select on customer to readers;
grant select, update (name) on customer to maria with grant option;
grant readers to maria;
grant execute on procedure totals to public;
insert into "País" values (1, 'España');
insert into "País" values (2, 'Åland');
insert into customer values (1, 'José Núñez', 1, 1234.56, 'T', '1970-02-28', '07:30:15.1234', '1999-12-31 23:59:59.9999', -32768, 9223372036854775807, 1e-300, 3.25, 123456.789, 'El corazón de la ñ', 'xyz', 'a b', 'plain');
insert into customer values (2, '', 2, 0, 'F', '0001-01-01', '00:00', '9999-12-31 00:00', 32767, -9223372036854775807, -1.5, null, -0.001, '', '', '', '');
insert into customer (id, name) values (null, null);
update customer set name = 'Zoë' where id = 2;
commit;
