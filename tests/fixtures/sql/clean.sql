-- Every column type and object type that Firebird 2.0 has, with no known upgrade problem.
create domain d_name as varchar(40) character set utf8 not null;
create domain d_money as numeric(18,4) default 0 check (value > -100000000000000);
create domain d_code as char(5) character set octets;
create generator g_customer;
create generator g_negative;
set generator g_negative to -42;
create exception e_stock 'Not enough stock';
create role r_sales;

create table customer (
    id integer not null,
    name d_name,
    city varchar(30) character set win1252 collate win_ptbr,
    code d_code,
    legacy varchar(20) character set none,
    fss varchar(20) character set unicode_fss,
    latin char(12) character set iso8859_1,
    constraint pk_customer primary key (id),
    constraint uq_customer_name unique (name)
);
create table kinds (
    id bigint not null primary key,
    small smallint default 7,
    whole integer,
    big bigint,
    n4 numeric(4,2),
    n9 numeric(9,3),
    n18 d_money,
    f float,
    d double precision,
    day_ date,
    time_ time,
    stamp timestamp,
    note blob sub_type text character set win1252,
    raw blob sub_type 0 segment size 100,
    doubled computed by (whole * 2)
);
create table orders (
    id integer not null primary key,
    customer_id integer not null,
    qty integer,
    constraint fk_orders_customer foreign key (customer_id) references customer (id)
        on delete cascade on update cascade,
    constraint ck_orders_qty check (qty > 0)
);
create table lines (order_id integer not null, line_no integer not null, label varchar(20),
    primary key (order_id, line_no));

create descending index ix_kinds_whole on kinds (whole);
create index ix_customer_upper on customer computed by (upper(name));
create index ix_lines_label on lines (label);
create view v_big (id, name) as select id, name from customer where id > 1 with check option;
comment on table customer is 'Who buys';
comment on column customer.city is 'Where they live';
comment on database is 'The clean fixture';
commit;

set term ^;
create trigger tr_customer for customer active before insert position 3 as
begin
    if (new.id is null) then new.id = gen_id(g_customer, 1);
end^
create trigger tr_lines for lines inactive after update or delete position 0 as
begin
    exception e_stock;
end^
create procedure p_inner (a integer, b varchar(10) = 'x') returns (c integer) as
declare variable i integer;
begin
    i = 0;
    while (i < a) do i = i + 1;
    c = i;
    suspend;
end^
create procedure p_outer (a integer) returns (c integer) as
begin
    for select c from p_inner(:a) into :c do suspend;
end^
set term ;^

grant select, insert on customer to r_sales;
grant update (city) on customer to public;
grant execute on procedure p_outer to r_sales with grant option;
grant select on customer to procedure p_outer;
grant r_sales to maria;
commit;

insert into customer (name, city, code, legacy, fss, latin) values ('José Muñoz', 'Málaga', 'A1', 'plain', 'abc', 'café');
insert into customer (name, city, code, legacy, fss, latin) values ('Zoë', null, null, '', null, '');
insert into customer (name, city, code, legacy, fss, latin) values ('Señor', 'Lodz', 'ÿ', null, 'x', 'ü');
insert into kinds values (9223372036854775807, -32768, -2147483648, -9223372036854775807, -99.99, 123456.789, 12345678901234.5678, 0.1, 1.2345678901234567e300, '0001-01-01', '23:59:59.9999', '1899-12-31 00:00:00.0001', 'nota ñ', 'raw');
insert into kinds values (-1, null, 21, null, null, null, -0.0001, -0.0, 2.2e-300, '9999-12-31', null, '2008-02-29 12:00:00', '', null);
insert into kinds (id) values (0);
insert into orders values (1, 1, 5);
insert into orders values (2, 2, 1);
insert into lines values (1, 1, 'one');
insert into lines values (1, 2, null);
commit;
alter index ix_lines_label inactive;
commit;
