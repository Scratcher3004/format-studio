# Overview of the fixture format

This text is written by hand. The tables below are generated from the definitions.

<!-- fs:conventions -->

The main header is [[size:MainHeader]] bytes long and starts with the magic number [[value:MainHeader.magic]].
The address of the journal is at offset [[offset:MainHeader.journalBlock]] of the header.

## Header

<!-- fs:layout MainHeader BlockAddress -->

<!-- fs:include _chunk-notes.md shift=1 -->

## Section header

<!-- fs:layout SectionHeader as=entry level=3 -->

<!-- fs:skip Counted GpuCell -->

## Journal

<!-- fs:remaining match="types/journal/**" group=kind level=4 -->

## Contents of this document

<!-- fs:index scope=document -->
